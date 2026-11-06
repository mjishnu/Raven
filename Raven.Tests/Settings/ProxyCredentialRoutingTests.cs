using System.Net;
using System.Net.Sockets;
using System.Text;
using StoreListings.Library;

namespace Raven.Tests.Settings;

[Collection(ProxyManagerState.Name)]
public sealed class ProxyCredentialRoutingTests : IDisposable
{
    private static readonly Uri s_target = new("https://raven-proxy.invalid/");
    private readonly IWebProxy? _previous = ProxyManager.Proxy;

    public void Dispose() => ProxyManager.Proxy = _previous;

    [Theory]
    [InlineData("http://other.example:8080")]
    [InlineData("http://proxy.example:8081")]
    [InlineData("https://proxy.example:8080")]
    public void SharedProxy_DoesNotGiveCredentialsToAnotherAuthority(string challengedProxy)
    {
        ProxyManager.SetProxy("http://proxy.example:8080", new NetworkCredential("dummy-user", "dummy-password"));
        _ = ProxyManager.SharedProxy.GetProxy(s_target);

        Assert.Null(ProxyManager.SharedProxy.Credentials!.GetCredential(new Uri(challengedProxy), "Basic"));
    }

    [Fact]
    public void SharedProxy_KeepsAuthorityScopedSystemProxyCredentialsAndBypass()
    {
        var address = new Uri("http://system-proxy.example:8080");
        var systemProxy = new SystemProxy(address);
        ProxyManager.Proxy = systemProxy;

        Assert.Equal(address, ProxyManager.SharedProxy.GetProxy(s_target));
        Assert.Equal("system-dummy-password",
            ProxyManager.SharedProxy.Credentials!.GetCredential(address, "Basic")!.Password);
        Assert.False(ProxyManager.SharedProxy.IsBypassed(s_target));
        Assert.True(ProxyManager.SharedProxy.IsBypassed(new Uri("https://bypassed.invalid/")));
        Assert.Null(ProxyManager.SharedProxy.Credentials!.GetCredential(s_target, "Basic"));

        ProxyManager.UseDirect();
        Assert.True(ProxyManager.SharedProxy.IsBypassed(s_target));
        Assert.Null(ProxyManager.SharedProxy.Credentials!.GetCredential(address, "Basic"));
    }

    [Fact]
    public void SharedProxy_DirectRouteDoesNotAuthorizeOriginForProxyCredentials()
    {
        ProxyManager.Proxy = new DirectRouteProxy();

        Assert.Equal(s_target, ProxyManager.SharedProxy.GetProxy(s_target));
        Assert.Null(ProxyManager.SharedProxy.Credentials!.GetCredential(s_target, "Basic"));
    }

    [Fact]
    public async Task SharedProxy_LateOldRouteCannotAuthorizeCurrentProxyCredentials()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var oldAddress = new Uri("http://old-proxy.example:8080");
        var oldProxy = new DelayedProxy(oldAddress, timeout.Token);
        ProxyManager.Proxy = oldProxy;
        var route = Task.Run(() => ProxyManager.SharedProxy.GetProxy(s_target), CancellationToken.None);
        try
        {
            await oldProxy.Resolving.Task.WaitAsync(timeout.Token);
            ProxyManager.SetProxy("http://new-proxy.example:8080", new NetworkCredential("new-dummy-user", "new-dummy-password"));
            oldProxy.Release.TrySetResult();
            Assert.Equal(oldAddress, await route.WaitAsync(timeout.Token));
            Assert.Null(ProxyManager.SharedProxy.Credentials!.GetCredential(oldAddress, "Basic"));
        }
        finally
        {
            oldProxy.Release.TrySetResult();
            await route.WaitAsync(timeout.Token);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedProxy_DelayedConnectChallengeCannotUseAnotherEndpointCredentials(bool switchEndpoint)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var oldProxy = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var challenge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(token);
            using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            received.TrySetResult(await ReadHeaderAsync(reader, token) ?? string.Empty);
            await challenge.Task.WaitAsync(token);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"regression\"\r\nContent-Length: 0\r\n\r\n"), token);
            string? retry;
            try { retry = await ReadHeaderAsync(reader, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
            if (retry is not null)
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), token);
            return retry;
        }, CancellationToken.None);

        ProxyManager.SetProxy(oldProxy, new NetworkCredential("old-dummy-user", "old-dummy-password"));
        using var client = new HttpClient(new SocketsHttpHandler { Proxy = ProxyManager.SharedProxy, UseProxy = true });
        var pending = client.GetAsync(s_target, token);
        string? retry;
        try
        {
            var initial = await received.Task.WaitAsync(token);
            Assert.StartsWith("CONNECT raven-proxy.invalid:443 HTTP/1.1", initial);
            Assert.DoesNotContain("Proxy-Authorization:", initial, StringComparison.OrdinalIgnoreCase);
            ProxyManager.SetProxy(switchEndpoint ? new Uri("http://127.0.0.1:9") : oldProxy,
                new NetworkCredential("new-dummy-user", "new-dummy-password"));
            challenge.TrySetResult();
            try { using var response = await pending; }
            catch (HttpRequestException) { } // The loopback proxy rejects the tunnel after observing authentication.
            await timeout.CancelAsync();
            retry = await server;
        }
        finally
        {
            challenge.TrySetResult();
            await timeout.CancelAsync();
            listener.Stop();
            try { await server; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            try { using var response = await pending; }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
        }

        var newAuthorization = "Proxy-Authorization: Basic "
            + Convert.ToBase64String(Encoding.ASCII.GetBytes("new-dummy-user:new-dummy-password"));
        if (switchEndpoint)
            Assert.DoesNotContain(newAuthorization, retry ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        else
            Assert.Contains(newAuthorization, retry ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string?> ReadHeaderAsync(StreamReader reader, CancellationToken token)
    {
        var lines = new List<string>();
        while (await reader.ReadLineAsync(token) is { } line && line.Length > 0)
            lines.Add(line);
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private sealed class DelayedProxy(Uri address, CancellationToken token) : IWebProxy
    {
        public TaskCompletionSource Resolving { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ICredentials? Credentials { get; set; } = new NetworkCredential("old-dummy-user", "old-dummy-password");
        public Uri GetProxy(Uri destination)
        {
            Resolving.TrySetResult();
            Release.Task.Wait(token);
            return address;
        }
        public bool IsBypassed(Uri host) => false;
    }

    // IWebProxy also allows GetProxy == destination to signal direct routing when
    // IsBypassed returns false; an origin is never an authentication authority for the proxy.
    private sealed class DirectRouteProxy : IWebProxy
    {
        public ICredentials? Credentials { get; set; } = new NetworkCredential("proxy-dummy-user", "proxy-dummy-password");
        public Uri GetProxy(Uri destination) => destination;
        public bool IsBypassed(Uri host) => false;
    }

    // A non-WebProxy implementation models the multi-route system/PAC contract.
    private sealed class SystemProxy(Uri address) : IWebProxy
    {
        public ICredentials? Credentials { get; set; } = new NetworkCredential("system-dummy-user", "system-dummy-password");
        public Uri GetProxy(Uri destination) => IsBypassed(destination) ? destination : address;
        public bool IsBypassed(Uri host) => host.Host == "bypassed.invalid";
    }
}
