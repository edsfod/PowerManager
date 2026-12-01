using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using PowerManager.Core.Contracts;

namespace PowerManager.Platform.Ipc;

/// <summary>
/// 单用户 SID ACL 保护的 Named Pipe 服务端/客户端（UI / pmctl ↔ Agent，ADR-0006）。
/// 服务端并发监听 4 路实例，单次连接读写均设超时，避免单个慢客户端卡死整个通道。
/// </summary>
public sealed class AgentNamedPipeServer : IDisposable
{
    private const int ListenerCount = 4;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(5);

    private readonly string _pipeName;
    private readonly Func<AgentIpcRequest, CancellationToken, Task<AgentIpcResponse>> _handler;
    private readonly Action<string>? _reportError;
    private readonly CancellationTokenSource _cts = new();
    private Task? _listenTask;

    public AgentNamedPipeServer(
        Func<AgentIpcRequest, Task<AgentIpcResponse>> handler,
        string pipeName = IpcConstants.AgentPipeName,
        Action<string>? reportError = null)
        : this((request, _) => handler(request), pipeName, reportError) { }

    public AgentNamedPipeServer(
        Func<AgentIpcRequest, CancellationToken, Task<AgentIpcResponse>> handler,
        string pipeName = IpcConstants.AgentPipeName,
        Action<string>? reportError = null)
    {
        _handler = handler;
        _pipeName = pipeName;
        _reportError = reportError;
    }

    public void Start()
    {
        var ct = _cts.Token;
        _listenTask = Task.WhenAll(Enumerable.Range(0, ListenerCount)
            .Select(_ => Task.Run(() => ListenLoopAsync(ct), ct)));
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string stage = "listen";
            try
            {
                using var server = CreateCurrentUserPipeServer(_pipeName);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                stage = "read request";
                using var requestDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                requestDeadline.CancelAfter(IoTimeout);
                string? line = await reader.ReadLineAsync(requestDeadline.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                stage = "handle request";
                AgentIpcResponse response;
                try
                {
                    var req = JsonSerializer.Deserialize<AgentIpcRequest>(line);
                    if (req is null)
                    {
                        response = new AgentIpcResponse(false, "空请求。");
                    }
                    else
                    {
                        using var peer = new CancellationTokenSource();
                        var handling = _handler(req, peer.Token);
                        if (!handling.IsCompleted)
                        {
                            // 单连接单行协议：读到 EOF 说明对端已关闭，取消仍在排队中的处理请求
                            using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            var closed = reader.ReadAsync(new char[1].AsMemory(), watch.Token).AsTask();
                            await Task.WhenAny(handling, closed).ConfigureAwait(false);
                            watch.Cancel();
                            try { await closed.ConfigureAwait(false); }
                            catch (OperationCanceledException) when (watch.IsCancellationRequested) { }
                            catch (IOException) { /* 对端断开 */ }

                            if (!handling.IsCompleted)
                            {
                                peer.Cancel();
                                _reportError?.Invoke($"IPC {req.Command}: client disconnected while awaiting handler.");
                                continue;
                            }
                        }

                        response = await handling.ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _reportError?.Invoke($"IPC {stage}: {ex}");
                    response = new AgentIpcResponse(false, ex.Message);
                }

                stage = "write response";
                // 允许已完成的 RestoreOriginal 在退出前把回执发回客户端
                using var responseDeadline = new CancellationTokenSource(IoTimeout);
                byte[] reply = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(response) + "\n");
                await server.WriteAsync(reply, responseDeadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                _reportError?.Invoke($"IPC timeout ({stage}).");
            }
            catch (Exception ex)
            {
                _reportError?.Invoke($"IPC {stage}: {ex}");
                if (stage == "listen")
                {
                    try { await Task.Delay(200, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
    }

    private static NamedPipeServerStream CreateCurrentUserPipeServer(string pipeName)
    {
        var currentUser = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("无法获取当前用户 SID。");

        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(currentUser, PipeAccessRights.FullControl, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: ListenerCount,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 4096,
            outBufferSize: 4096,
            pipeSecurity: security);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listenTask?.Wait(IoTimeout); }
        catch (AggregateException ex) when (ex.InnerExceptions.All(e => e is OperationCanceledException)) { }
        catch { /* 忽略关闭超时 */ }
        _cts.Dispose();
    }
}

public sealed class AgentResponseTimeoutException()
    : TimeoutException("Agent 未在规定时间内响应已连接的请求。")
{
}

public static class AgentNamedPipeClient
{
    public static async Task<AgentIpcResponse> SendAsync(
        AgentIpcRequest request,
        string pipeName = IpcConstants.AgentPipeName,
        int timeoutMs = 3000,
        CancellationToken ct = default,
        int? responseTimeoutMs = null)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);

        using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(responseTimeoutMs ?? timeoutMs);

        string? line;
        try
        {
            byte[] requestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request) + "\n");
            await client.WriteAsync(requestBytes, deadline.Token).ConfigureAwait(false);
            line = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new AgentResponseTimeoutException();
        }

        if (string.IsNullOrWhiteSpace(line))
        {
            return new AgentIpcResponse(false, "Agent 未返回有效响应。");
        }

        return JsonSerializer.Deserialize<AgentIpcResponse>(line)
            ?? new AgentIpcResponse(false, "无法解析 Agent 响应。");
    }
}
