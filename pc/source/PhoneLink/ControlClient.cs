using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneLink;

/// <summary>
/// 控制通道 PC 半边：监听 127.0.0.1:54348（经 adb reverse），手机端 ControlChannel 主动拨入。
/// 协议：握手 手机发 PhoneLink3 / PC 回 PhoneLink4，之后换行分隔 UTF-8 JSON 双向收发。
/// PC→手机命令自动加自增 id 并等待 ack（3 秒无回执仅记日志——手机端未部署控制通道时的预期表现）。
/// 手机未部署时表现为"无连接"：不重试不报错，静默等待。
/// </summary>
public sealed class ControlClient : IDisposable
{
    const string HsIn = "PhoneLink3";
    const string HsOut = "PhoneLink4";

    TcpListener? _listener;
    volatile bool _running;
    TcpClient? _client;
    StreamWriter? _writer;
    volatile bool _connected;
    readonly object _writeLock = new();
    int _nextId;
    readonly HashSet<int> _pending = new();   // 已发出待 ack 的命令 id（ack/超时/断连三路清除）
    string _lastAcceptError = "";             // 监听异常去重（端口被占时避免 1 条/秒刷屏）

    public int Port { get; set; } = 54348;
    public bool Connected => _connected;
    public event Action<string>? OnLog;
    /// <summary>手机端 hello（能力上报 JSON 原文）。</summary>
    public event Action<string>? OnHello;
    /// <summary>其余手机上报（state 事件等 JSON 原文）。</summary>
    public event Action<string>? OnMessage;
    /// <summary>命令回执（ack）：参数=(命令 id, ok)。ok=false = 手机端报忙/不支持（如 record.set 撞车）。</summary>
    public event Action<int, bool>? AckReceived;

    public void Start()
    {
        if (_running) return;
        _running = true;
        new Thread(AcceptLoop) { IsBackground = true, Name = "CtrlAccept" }.Start();
    }

    void AcceptLoop()
    {
        while (_running)
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, Port);
                _listener.Start();
                while (_running)
                {
                    var client = _listener.AcceptTcpClient();
                    HandlePeer(client);   // 单手机场景：同步处理，断开后回到 accept
                }
            }
            catch (Exception ex)
            {
                // Dispose 关闭监听会以 10004 中断阻塞中的 Accept——正常退出路径，不可外逃（会杀进程）
                if (_running)
                {
                    // 只在错误变化时记日志（端口被占等持续性错误否则 1 条/秒刷屏）
                    if (ex.Message != _lastAcceptError)
                    {
                        _lastAcceptError = ex.Message;
                        OnLog?.Invoke($"控制通道监听: {ex.Message}");
                    }
                    Thread.Sleep(1000);
                }
            }
            finally { try { _listener?.Stop(); } catch { } }
        }
    }

    void HandlePeer(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            // 握手：读 PhoneLink3，回 PhoneLink4（2 秒读超时防半开连接挂住 accept）
            var expect = Encoding.ASCII.GetBytes(HsIn);
            var got = new byte[expect.Length];
            stream.ReadTimeout = 2000;
            int read = 0;
            while (read < got.Length)
            {
                int n = stream.Read(got, read, got.Length - read);
                if (n <= 0) return;
                read += n;
            }
            if (!got.AsSpan().SequenceEqual(expect)) { OnLog?.Invoke("控制通道握手令牌不符"); return; }
            var reply = Encoding.ASCII.GetBytes(HsOut);
            stream.Write(reply);
            stream.Flush();
            stream.ReadTimeout = Timeout.Infinite;   // 转入阻塞读（NetworkStream 不接受 0，会抛异常）

            _client = client;
            _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            _connected = true;
            OnLog?.Invoke("控制通道已接入");

            var reader = new StreamReader(stream, new UTF8Encoding(false));
            while (_running)
            {
                var line = reader.ReadLine();
                if (line == null) break;
                if (line.Length == 0) continue;
                // 行长上限：异常源（本机任意进程可连 reverse 端口）发超长无换行数据时防内存放大
                if (line.Length > 1_000_000) { OnLog?.Invoke("控制通道收到超长行，断开重连"); break; }
                Dispatch(line);
            }
        }
        catch (Exception ex)
        {
            if (_running) OnLog?.Invoke($"控制通道: {ex.Message}");
        }
        finally
        {
            _connected = false;
            lock (_pending) _pending.Clear();
            // 局部 client 兜底关闭：握手失败/中途断开路径在 _client 赋值前就 return，不关会漏 socket
            try { client?.Close(); } catch { }
            _client = null;
            lock (_writeLock) { _writer = null; }   // 与 Send 的检查协议同锁，防"读到新 _connected 旧 _writer"
            if (_running) OnLog?.Invoke("控制通道断开");
        }
    }

    void Dispatch(string line)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (Exception ex) { OnLog?.Invoke($"控制通道收到无法解析的行（已忽略）: {ex.Message}"); return; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("ack", out var ackEl) && ackEl.ValueKind == JsonValueKind.Number)
            {
                // ack 解析单独守卫：畸形数字（1.5/超大值）不能断掉整条控制连接
                if (!ackEl.TryGetInt32(out var id)) return;
                lock (_pending) _pending.Remove(id);
                bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                AckReceived?.Invoke(id, ok);
                return;
            }
            var raw = root.GetRawText();
            if (root.TryGetProperty("hello", out _)) OnHello?.Invoke(raw);
            else OnMessage?.Invoke(raw);
        }
    }

    /// <summary>发送命令（注入自增 id；3 秒无 ack 记一条日志后放弃）。未连接时静默丢弃返回 -1。
    /// 返回分配的命令 id（供 ack 关联，如录像报忙回弹）。</summary>
    public int Send(JsonObject msg) => Send(msg, warnOnNoAck: true);

    /// <summary>warnOnNoAck=false 用于周期状态探针：旧手机端/忙时无回执不刷"无回执"日志。</summary>
    public int Send(JsonObject msg, bool warnOnNoAck)
    {
        if (!_connected || msg is null) return -1;
        int id;
        lock (_writeLock)
        {
            if (!_connected || _writer == null) return -1;   // 与 finally 清理同锁，避免读到撕裂状态
            id = ++_nextId;
            msg["id"] = id;
            lock (_pending) _pending.Add(id);
            try { _writer.WriteLine(msg.ToJsonString()); }
            catch
            {
                lock (_pending) _pending.Remove(id);
                return -1;
            }
        }
        // 3 秒无回执：仅记日志（ack 语义在手机端重连后由全量 sync 兜底，PC 不阻塞等待）
        System.Threading.Timer timer = null!;
        timer = new System.Threading.Timer(_ =>
        {
            try
            {
                bool pending;
                lock (_pending) pending = _pending.Remove(id);
                if (pending && warnOnNoAck)
                    OnLog?.Invoke($"控制命令 #{id} 无回执（命令可能未生效，已放弃）");
            }
            finally { timer.Dispose(); }
        }, null, 3000, Timeout.Infinite);
        return id;
    }

    /// <summary>立即重建监听（控制端口修改后调用）：Stop 中断 Accept，循环用新端口重建。
    /// 已建立的连接不受影响，断开后手机端重连进新端口。</summary>
    public void RestartListening()
    {
        try { _listener?.Stop(); } catch { }
        Log.Info("控制通道监听已重建（新端口生效）");
    }

    public void Dispose()
    {
        _running = false;
        try { _listener?.Stop(); } catch { }
        try { _client?.Close(); } catch { }
    }
}
