using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Raven.Core.Tests.Downloads;

/// <summary>
/// A minimal HTTP/1.1 file server on 127.0.0.1 for exercising the real download code without the
/// internet. Every request gets the response chosen by <see cref="Respond"/>.
/// </summary>
internal sealed class LocalHttpServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private int _requestCount;

    public Func<string, (int Status, byte[] Body)> Respond { get; set; } = _ => (404, []);

    /// <summary>When true, GET responses send half the body and then go silent until disposed.</summary>
    public bool StallMidBody { get; set; }

    public int RequestCount => Volatile.Read(ref _requestCount);

    public LocalHttpServer()
    {
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public string Url(string path) => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{path}";

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch
            {
                return;
            }
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync(_cts.Token) ?? string.Empty;
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(_cts.Token)))
                {
                    // Headers are ignored: every response is a full 200 (or the configured status).
                }

                Interlocked.Increment(ref _requestCount);
                var parts = requestLine.Split(' ');
                var method = parts.Length > 0 ? parts[0] : "GET";
                var path = parts.Length > 1 ? parts[1].TrimStart('/') : string.Empty;
                var (status, body) = Respond(path);

                var header =
                    $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\n"
                    + $"Content-Length: {body.Length}\r\n"
                    + "Content-Type: application/octet-stream\r\n"
                    + "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _cts.Token);
                if (method != "HEAD" && StallMidBody && body.Length > 1)
                {
                    await stream.WriteAsync(body.AsMemory(0, body.Length / 2), _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                    await Task.Delay(Timeout.Infinite, _cts.Token);
                }
                else if (method != "HEAD")
                    await stream.WriteAsync(body, _cts.Token);
                await stream.FlushAsync(_cts.Token);
            }
            catch
            {
                // Client went away or the server is shutting down.
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        _cts.Dispose();
    }
}
