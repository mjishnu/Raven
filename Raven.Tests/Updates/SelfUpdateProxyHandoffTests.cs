using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Text;
using Raven.Core.Updates;

namespace Raven.Tests.Updates;

public sealed class SelfUpdateProxyHandoffTests
{
    [Fact]
    public async Task TransfersCredentialsThroughAuthenticatedLocalPipe()
    {
        var expected = new SelfUpdateProxy(true, "socks5://localhost:1080", "synthetic-user", "synthetic-secret");
        using var transfer = new SelfUpdateProxyHandoff(expected);
        var send = transfer.SendAsync(Environment.ProcessId, TestContext.Current.CancellationToken);
        var received = await SelfUpdateProxyHandoff.ReceiveAsync(transfer.PipeName, TestContext.Current.CancellationToken);
        await send;
        Assert.Equal(expected, received);
        Assert.DoesNotContain("synthetic-secret", transfer.PipeName);
        Assert.DoesNotContain("synthetic-secret", received.ToString());
        Assert.DoesNotContain("synthetic-user", received.ToString());
    }

    [Fact]
    public async Task WrongProcessReceivesNoBytes()
    {
        using var transfer = new SelfUpdateProxyHandoff(new(true, "http://localhost:8080", "user", "secret"));
        var send = transfer.SendAsync(Environment.ProcessId == 1 ? 2 : 1, TestContext.Current.CancellationToken);
        using var client = new NamedPipeClientStream(".", transfer.PipeName, PipeDirection.In, PipeOptions.Asynchronous);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => send);
        var bytes = new byte[1];
        Assert.Equal(0, await client.ReadAsync(bytes, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task MissingClientCanBeCancelled()
    {
        using var transfer = new SelfUpdateProxyHandoff(new());
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer.SendAsync(Environment.ProcessId, cancel.Token));
    }

    [Fact]
    public async Task ConnectedSenderThatNeverWritesCanBeCancelled()
    {
        var name = $"Raven.UpdateProxy.{Environment.ProcessId}.{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var receive = SelfUpdateProxyHandoff.ReceiveAsync(name, cancel.Token);
        await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive);
    }

    [Fact]
    public async Task LegacyMissingHandoffUsesSystemProxy()
        => Assert.Equal(new SelfUpdateProxy(), await SelfUpdateProxyHandoff.ReceiveAsync(null, TestContext.Current.CancellationToken));

    [Theory]
    [InlineData("")]
    [InlineData("other-pipe")]
    [InlineData("Raven.UpdateProxy.0.00000000000000000000000000000000")]
    [InlineData("Raven.UpdateProxy.1.bad-guid")]
    [InlineData("Raven.UpdateProxy.1.00000000000000000000000000000000\\extra")]
    public async Task MalformedNamesFailBeforeConnection(string name)
        => await Assert.ThrowsAsync<InvalidDataException>(() => SelfUpdateProxyHandoff.ReceiveAsync(name, TestContext.Current.CancellationToken));

    [Fact]
    public async Task ServerIdentityIsChecked()
    {
        var wrongPid = Environment.ProcessId == 1 ? 2 : 1;
        var name = $"Raven.UpdateProxy.{wrongPid}.{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var receive = SelfUpdateProxyHandoff.ReceiveAsync(name, TestContext.Current.CancellationToken);
        await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => receive);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("{\"useProxy\":false,\"address\":\"http://localhost:8080\",\"username\":null,\"password\":null}")]
    [InlineData("{\"useProxy\":\"true\",\"address\":null,\"username\":null,\"password\":null}")]
    [InlineData("{\"useProxy\":true,\"useProxy\":false,\"address\":null,\"username\":null,\"password\":null}")]
    [InlineData("{\"useProxy\":true,\"address\":null,\"username\":null,\"password\":null,\"endpoint\":\"https://evil.invalid\"}")]
    public async Task MalformedPayloadFailsClosed(string json)
        => await RejectPayload(Encoding.UTF8.GetBytes(json));

    [Fact]
    public async Task OversizedPayloadFailsBeforeAllocation()
        => await RejectPayload([], 65_537);

    [Fact]
    public void SystemDirectAndCustomHandlersPreserveRouteAndDefaultTls()
    {
        using var system = new SelfUpdateProxy().CreateHandler();
        Assert.True(system.UseProxy);
        Assert.Null(system.Proxy);
        using var direct = new SelfUpdateProxy(false).CreateHandler();
        Assert.False(direct.UseProxy);
        using var custom = new SelfUpdateProxy(true, "https://localhost:8443", "user", "secret").CreateHandler();
        var proxy = Assert.IsType<WebProxy>(custom.Proxy);
        Assert.Equal(new Uri("https://localhost:8443"), proxy.Address);
        var credentials = Assert.IsType<NetworkCredential>(proxy.Credentials);
        Assert.Equal("user", credentials.UserName);
        Assert.Equal("secret", credentials.Password);
        Assert.Null(custom.SslOptions.RemoteCertificateValidationCallback);
        Assert.Null(custom.SslOptions.CertificateChainPolicy);
        Assert.False(custom.AllowAutoRedirect);
    }

    [Theory]
    [InlineData("ftp://localhost:21")]
    [InlineData("http://user:synthetic-secret@localhost:8080")]
    [InlineData("http://localhost:8080/path")]
    [InlineData("http://localhost:8080/?password=synthetic-secret")]
    [InlineData("http://localhost:8080/?")]
    [InlineData("http://localhost:8080/#synthetic-secret")]
    public void InvalidAddressesDoNotLeakSecrets(string address)
    {
        var error = Assert.Throws<InvalidDataException>(() => new SelfUpdateProxy(true, address).CreateHandler());
        Assert.DoesNotContain("synthetic-secret", error.ToString());
    }

    [Theory]
    [InlineData("http://localhost:8080")]
    [InlineData("https://localhost:8443")]
    [InlineData("socks4://localhost:1080")]
    [InlineData("socks4a://localhost:1080")]
    [InlineData("socks5://localhost:1080")]
    public void SupportedCustomSchemesAreAccepted(string address)
    {
        using var handler = new SelfUpdateProxy(true, address).CreateHandler();
        Assert.True(handler.UseProxy);
    }

    private static async Task RejectPayload(byte[] bytes, int? declaredLength = null)
    {
        var name = $"Raven.UpdateProxy.{Environment.ProcessId}.{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var receive = SelfUpdateProxyHandoff.ReceiveAsync(name, TestContext.Current.CancellationToken);
        await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
        var length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, declaredLength ?? bytes.Length);
        await server.WriteAsync(length, TestContext.Current.CancellationToken);
        await server.WriteAsync(bytes, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidDataException>(() => receive);
    }
}
