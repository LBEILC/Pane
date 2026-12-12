using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Pane.Contracts;

namespace Pane.Services.Cloud;

internal sealed class LanConnection(TcpClient tcp, LanCredentials identity, X509Certificate2 certificate) : IDisposable
{
    readonly SslStream tls = new(tcp.GetStream(), false, (_, cert, _, _) => cert != null);
    internal async Task<string> Authenticate(bool server, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var abort = timeout.Token.Register(tcp.Dispose);
        if (server)
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate,
                EnabledSslProtocols = SslProtocols.Tls13, ClientCertificateRequired = true, AllowRenegotiation = false }, timeout.Token);
        else
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "pane.local",
                ClientCertificates = [certificate], LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate,
                EnabledSslProtocols = SslProtocols.Tls13, AllowRenegotiation = false }, timeout.Token);
        if (!tls.IsMutuallyAuthenticated || tls.RemoteCertificate == null) throw new AuthenticationException();
        await WriteJson(identity.Envelope(), timeout.Token);
        var envelope = await ReadJson(timeout.Token);
        using var cert = new X509Certificate2(tls.RemoteCertificate);
        string peer;
        try { peer = identity.Authenticate(envelope, cert); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            await WriteJson(new() { ["error"] = "denied" }, timeout.Token);
            throw new AuthenticationException("denied", e);
        }
        await WriteJson(new() { ["ok"] = true }, timeout.Token);
        if ((bool?)(await ReadJson(timeout.Token))["ok"] != true) throw new AuthenticationException("denied");
        return peer;
    }

    internal async Task Write(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        byte[] header = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await tls.WriteAsync(header, timeout.Token);
        await tls.WriteAsync(data, timeout.Token);
    }
    internal Task WriteJson(JsonObject body, CancellationToken ct) => Write(System.Text.Encoding.UTF8.GetBytes(body.ToJsonString()), ct);

    async Task<int> Length(CancellationToken ct)
    {
        byte[] header = new byte[4]; await tls.ReadExactlyAsync(header, ct);
        return BinaryPrimitives.ReadInt32BigEndian(header);
    }
    internal async Task<JsonObject> ReadJson(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        int size = await Length(timeout.Token);
        if (size is < 2 or > 16384) throw new InvalidDataException();
        var bytes = new byte[size]; await tls.ReadExactlyAsync(bytes, timeout.Token);
        return JsonNode.Parse(bytes)!.AsObject();
    }
    internal async Task ReadChunk(Memory<byte> buffer, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        if (await Length(timeout.Token) != buffer.Length) throw new InvalidDataException("verify_failed");
        await tls.ReadExactlyAsync(buffer, timeout.Token);
    }
    public void Dispose() { tcp.Dispose(); tls.Dispose(); }
}

internal static class LanClient
{
    internal static async Task<T> Connect<T>(IPEndPoint peer, IPAddress local, LanCredentials identity,
        X509Certificate2 cert, Func<string, LanConnection, Task<T>> action, CancellationToken ct)
    {
        using var tcp = new TcpClient(new IPEndPoint(local, 0));
        using var stop = ct.Register(tcp.Dispose);
        using (var dial = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            dial.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(peer, dial.Token);
        }
        using var connection = new LanConnection(tcp, identity, cert);
        string device = await connection.Authenticate(false, ct);
        return await action(device, connection);
    }
}
