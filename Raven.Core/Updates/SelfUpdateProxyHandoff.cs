using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Raven.Core.Updates;

/// <summary>Untrusted transport preferences; these never configure release authority or TLS trust.</summary>
public sealed record SelfUpdateProxy(bool UseProxy = true, string? Address = null, string? Username = null, string? Password = null)
{
    public override string ToString() => "SelfUpdateProxy { transport settings redacted }";

    public SocketsHttpHandler CreateHandler()
    {
        Validate();
        return new SocketsHttpHandler
        {
            UseProxy = UseProxy,
            Proxy = Address is null ? null : new WebProxy(new Uri(Address))
            {
                Credentials = Username is null ? null : new NetworkCredential(Username, Password)
            },
            AllowAutoRedirect = false
        };
    }

    internal void Validate()
    {
        if (Address is null)
        {
            if (Username is not null || Password is not null)
                throw new InvalidDataException("Proxy credentials require a custom proxy.");
            return;
        }
        if (!UseProxy || !Uri.TryCreate(Address, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5")
            || string.IsNullOrEmpty(uri.Host) || uri.Port <= 0 || uri.UserInfo.Length != 0
            || uri.AbsolutePath is not ("/" or "") || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || (Username is null && Password is not null))
            throw new InvalidDataException("Invalid update proxy configuration.");
    }
}

/// <summary>One-use local handoff that discloses credentials only to the exact launched process.</summary>
public sealed partial class SelfUpdateProxyHandoff : IDisposable
{
    private const string Prefix = "Raven.UpdateProxy.";
    private const int MaximumPayload = 64 * 1024;
    private readonly SelfUpdateProxy _proxy;
    private readonly NamedPipeServerStream _server;
    private int _sent;

    public SelfUpdateProxyHandoff(SelfUpdateProxy proxy)
    {
        ArgumentNullException.ThrowIfNull(proxy);
        proxy.Validate();
        _proxy = proxy;
        PipeName = Prefix + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "." + Guid.NewGuid().ToString("N");
        // Reject remote clients before using a Windows PID as authentication. A custom native
        // handle avoids adding a pipe ACL package and permits same-user and alternate-admin UAC.
        var handle = CreateNamedPipe(@"\\.\pipe\" + PipeName,
            0x00000002 | 0x40000000 | 0x00080000, // outbound, overlapped, first instance
            0x00000008, 1, MaximumPayload, MaximumPayload, 0, IntPtr.Zero); // reject remote clients
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, "Could not create the update proxy handoff.");
        }
        try { _server = new NamedPipeServerStream(PipeDirection.Out, true, false, handle); }
        catch { handle.Dispose(); throw; }
    }

    public string PipeName { get; }

    public async Task SendAsync(int expectedClientProcessId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedClientProcessId);
        if (Interlocked.Exchange(ref _sent, 1) != 0)
            throw new InvalidOperationException("The update proxy handoff was already used.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await _server.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(_server.SafePipeHandle, out var clientPid)
                || clientPid != (uint)expectedClientProcessId)
                throw new InvalidDataException("Unexpected update proxy recipient.");

            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                writer.WriteBoolean("useProxy", _proxy.UseProxy);
                writer.WriteString("address", _proxy.Address);
                writer.WriteString("username", _proxy.Username);
                writer.WriteString("password", _proxy.Password);
                writer.WriteEndObject();
            }
            if (output.Length > MaximumPayload)
                throw new InvalidDataException("The update proxy configuration is too large.");
            var payload = output.ToArray();
            try
            {
                var length = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(length, payload.Length);
                await _server.WriteAsync(length, deadline.Token).ConfigureAwait(false);
                await _server.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
                await _server.FlushAsync(deadline.Token).ConfigureAwait(false);
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(payload); }
        }
        finally { _server.Dispose(); }
    }

    public static async Task<SelfUpdateProxy> ReceiveAsync(string? pipeName, CancellationToken cancellationToken = default)
    {
        if (pipeName is null) return new();
        if (!pipeName.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid update proxy handoff name.");
        var fields = pipeName[Prefix.Length..].Split('.');
        if (fields.Length != 2
            || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var serverPid) || serverPid <= 0
            || fields[1].Length != 32 || !Guid.TryParseExact(fields[1], "N", out _))
            throw new InvalidDataException("Invalid update proxy handoff name.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        // Never let a lower-privilege server impersonate an elevated updater.
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Anonymous);
        await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var actualPid) || actualPid != (uint)serverPid)
            throw new InvalidDataException("Unexpected update proxy sender.");
        var lengthBytes = new byte[4];
        await client.ReadExactlyAsync(lengthBytes, deadline.Token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
        if (length <= 0 || length > MaximumPayload)
            throw new InvalidDataException("Invalid update proxy configuration size.");
        var payload = new byte[length];
        try
        {
            await client.ReadExactlyAsync(payload, deadline.Token).ConfigureAwait(false);
            return Parse(payload);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(payload); }
    }

    private static SelfUpdateProxy Parse(byte[] payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid update proxy configuration.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (property.Name is not ("useProxy" or "address" or "username" or "password") || !names.Add(property.Name))
                    throw new InvalidDataException("Invalid update proxy configuration.");
            if (names.Count != 4 || root.GetProperty("useProxy").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Invalid update proxy configuration.");
            var proxy = new SelfUpdateProxy(root.GetProperty("useProxy").GetBoolean(),
                ReadString(root.GetProperty("address")), ReadString(root.GetProperty("username")), ReadString(root.GetProperty("password")));
            proxy.Validate();
            return proxy;
        }
        catch (JsonException) { throw new InvalidDataException("Invalid update proxy configuration."); }
    }

    private static string? ReadString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => element.GetString(),
        _ => throw new InvalidDataException("Invalid update proxy configuration.")
    };

    public void Dispose() => _server.Dispose();

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode,
        uint maximumInstances, uint outputBufferSize, uint inputBufferSize, uint timeout, IntPtr securityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
