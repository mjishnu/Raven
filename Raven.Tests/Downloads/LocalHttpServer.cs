using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Raven.Tests.Downloads;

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

    /// <summary>When true, GET responses send half the body and then close the connection.</summary>
    public bool CloseMidBody { get; set; }

    /// <summary>When true, a <c>Range: bytes=a-b</c> request gets a 206 with that slice, and HEAD advertises ranges.</summary>
    public bool HonorRanges { get; set; }
    public bool WrongContentRange { get; set; }

    /// <summary>Sent as a <c>Retry-After</c> header on every error response (status 400 and up) when set.</summary>
    public string? RetryAfter { get; set; }

    public int RequestCount => Volatile.Read(ref _requestCount);

    /// <summary>Every request received so far, in order; <c>Range</c> is the <c>bytes=</c> value, when sent.</summary>
    public IReadOnlyList<ServedRequest> Requests
    {
        get
        {
            lock (_requests)
                return [.. _requests];
        }
    }

    private readonly List<ServedRequest> _requests = [];

    internal sealed record ServedRequest(string Method, string Path, string? Range);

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
                string? range = null;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(_cts.Token)))
                {
                    // Only Range is read (when HonorRanges is set); other headers are ignored.
                    if (line.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase))
                        range = line["Range: bytes=".Length..];
                }

                Interlocked.Increment(ref _requestCount);
                var parts = requestLine.Split(' ');
                var method = parts.Length > 0 ? parts[0] : "GET";
                var path = parts.Length > 1 ? parts[1].TrimStart('/') : string.Empty;
                lock (_requests)
                    _requests.Add(new ServedRequest(method, path, range));
                var (status, body) = Respond(path);

                var extraHeaders = HonorRanges ? "Accept-Ranges: bytes\r\n" : string.Empty;
                if (status >= 400 && RetryAfter is not null)
                    extraHeaders += $"Retry-After: {RetryAfter}\r\n";
                if (HonorRanges && range is not null && status == 200)
                {
                    var bounds = range.Split('-');
                    var from = long.Parse(bounds[0], System.Globalization.CultureInfo.InvariantCulture);
                    var to = bounds[1].Length > 0 ? Math.Min(long.Parse(bounds[1], System.Globalization.CultureInfo.InvariantCulture), body.Length - 1) : body.Length - 1;
                    extraHeaders += $"Content-Range: bytes {(WrongContentRange ? from + 1 : from)}-{to}/{body.Length}\r\n";
                    body = body[(int)from..(int)(to + 1)];
                    status = 206;
                }

                var header =
                    $"HTTP/1.1 {status} {(status is 200 or 206 ? "OK" : "Error")}\r\n"
                    + $"Content-Length: {body.Length}\r\n"
                    + "Content-Type: application/octet-stream\r\n"
                    + extraHeaders
                    + "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _cts.Token);
                if (method != "HEAD" && StallMidBody && body.Length > 1)
                {
                    await stream.WriteAsync(body.AsMemory(0, body.Length / 2), _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                    await Task.Delay(Timeout.Infinite, _cts.Token);
                }
                else if (method != "HEAD" && CloseMidBody && body.Length > 1)
                {
                    await stream.WriteAsync(body.AsMemory(0, body.Length / 2), _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                    client.Client.LingerState = new LingerOption(true, 0);
                    return;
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
