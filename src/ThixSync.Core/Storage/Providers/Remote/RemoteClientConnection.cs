using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using ThixSync.Core.Infrastructure;
using ThixSync.Core.Remote;

namespace ThixSync.Core.Storage.Providers.Remote;

/// <summary>How a client signs in at the other computer: with the key of an earlier pairing, or with a pairing code (once).</summary>
internal abstract record RemoteCredentials
{
    /// <summary>"key:&lt;keyId&gt;:&lt;base64 key&gt;" or a pairing code ("1234-5678"); null for anything else.</summary>
    public static RemoteCredentials? Parse(string? secret)
    {
        if (secret is null)
        {
            return null;
        }

        var parts = secret.Trim().Split(':');
        if (parts is ["key", { Length: > 0 } keyId, { Length: > 0 } key])
        {
            try
            {
                return new DeviceKey(keyId, Convert.FromBase64String(key));
            }
            catch (FormatException)
            {
                return null;
            }
        }

        return RemoteCrypto.PairingDigits(secret) is { } digits ? new Pairing(digits) : null;
    }

    public sealed record DeviceKey(string KeyId, byte[] Key) : RemoteCredentials
    {
        /// <summary>The secret as the connection keeps it.</summary>
        public string Secret => $"key:{KeyId}:{Convert.ToBase64String(Key)}";
    }

    public sealed record Pairing(string Digits) : RemoteCredentials;
}

/// <summary>
/// One TLS connection of a client to a Remote server, signed in (see <see cref="RemoteProtocol"/>). The certificate of the server must
/// have the pinned fingerprint (none pinned yet: any, and <see cref="Fingerprint"/> tells which one it was).
/// </summary>
internal sealed class RemoteClientConnection : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(30);

    private readonly TcpClient _tcp;

    private RemoteClientConnection(TcpClient tcp, RemoteChannel channel, string fingerprint, string serverDevice)
    {
        _tcp = tcp;
        Channel = channel;
        Fingerprint = fingerprint;
        ServerDevice = serverDevice;
        LastUsed = DateTimeOffset.UtcNow;
    }

    public RemoteChannel Channel { get; }

    /// <summary>The fingerprint of the server's certificate ("AB:CD:…").</summary>
    public string Fingerprint { get; }

    /// <summary>The computer name of the server.</summary>
    public string ServerDevice { get; }

    public DateTimeOffset LastUsed { get; set; }

    /// <summary>
    /// Connects, checks the certificate and signs in. Returns the connection and, after a pairing, the new device key. Throws
    /// <see cref="StorageException"/> (Unreachable, Authentication …) or <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<(RemoteClientConnection Connection, RemoteCredentials.DeviceKey? NewKey)> OpenAsync(string host, int port, RemoteCredentials credentials,
        string? pinnedFingerprint, string deviceName, CancellationToken cancellationToken)
    {
        var tcp = new TcpClient { NoDelay = true };
        string? seenFingerprint = null;
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                connect.CancelAfter(ConnectTimeout);
                try
                {
                    await tcp.ConnectAsync(host, port, connect.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new StorageException(StorageErrorKind.Unreachable, F("{0} antwortet nicht (Port {1}).", "{0} does not answer (port {1}).", host, port));
                }
            }

            var tls = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            var channel = new RemoteChannel(tls);
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshake.CancelAfter(HandshakeTimeout);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    // self-signed by design: the pinned fingerprint is the trust, not a certificate authority
                    if (certificate is null)
                    {
                        return false;
                    }

                    seenFingerprint = RemoteCrypto.FingerprintOf(certificate);
                    return pinnedFingerprint is null || string.Equals(seenFingerprint, pinnedFingerprint, StringComparison.OrdinalIgnoreCase);
                },
            }, handshake.Token);

            var (serverDevice, newKey) = await SignInAsync(channel, credentials, seenFingerprint!, deviceName, handshake.Token);
            return (new RemoteClientConnection(tcp, channel, seenFingerprint!, serverDevice), newKey);
        }
        catch (AuthenticationException exception) when (pinnedFingerprint is not null && seenFingerprint is not null
            && !string.Equals(seenFingerprint, pinnedFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            tcp.Dispose();
            throw new StorageException(StorageErrorKind.Authentication,
                F("Der andere Computer hat sich verändert (Fingerabdruck stimmt nicht mehr). Wurde ThixSync auf {0} neu eingerichtet, die Verbindung " +
                "neu koppeln – sonst könnte jemand dazwischen sein.",
                "The other computer has changed (the fingerprint no longer matches). If ThixSync was set up again on {0}, pair the connection " +
                "again – otherwise someone could be in between.", host), exception);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new StorageException(StorageErrorKind.Unreachable, F("{0} hat die Anmeldung nicht rechtzeitig beantwortet.", "{0} did not answer the sign-in in time.", host));
        }
        catch (Exception exception) when (exception is not StorageException and not OperationCanceledException)
        {
            tcp.Dispose();
            throw Map(exception, host, port);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>A network problem as a <see cref="StorageException"/> (German, no secrets).</summary>
    public static StorageException Map(Exception exception, string host, int port) => exception switch
    {
        StorageException storage => storage,
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } =>
            new StorageException(StorageErrorKind.Unreachable, F("Den Computer „{0}“ gibt es im Netzwerk nicht (Name unbekannt).", "The computer “{0}” does not exist in the network (unknown name).", host), exception),
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
            new StorageException(StorageErrorKind.Unreachable, F("{0} nimmt keine Verbindung an (Port {1}) – ist ThixSync Remote dort eingeschaltet?", "{0} does not accept connections (port {1}) – is ThixSync Remote turned on there?", host, port), exception),
        SocketException => new StorageException(StorageErrorKind.Unreachable, F("{0} ist nicht erreichbar (Port {1}).", "{0} cannot be reached (port {1}).", host, port), exception),
        AuthenticationException => new StorageException(StorageErrorKind.Unreachable, F("Die verschlüsselte Verbindung zu {0} kam nicht zustande.", "The encrypted connection to {0} could not be established.", host), exception),
        _ => new StorageException(StorageErrorKind.Transient, F("Die Verbindung zu {0} wurde unterbrochen.", "The connection to {0} was interrupted.", host), exception),
    };

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Channel.DisposeAsync();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
        {
        }

        _tcp.Dispose();
    }

    private static async Task<(string ServerDevice, RemoteCredentials.DeviceKey? NewKey)> SignInAsync(RemoteChannel channel, RemoteCredentials credentials,
        string fingerprint, string deviceName, CancellationToken cancellationToken)
    {
        var clientNonce = RandomNumberGenerator.GetBytes(RemoteCrypto.NonceBytes);
        var keyId = (credentials as RemoteCredentials.DeviceKey)?.KeyId;
        await channel.WriteJsonAsync(RemoteFrameType.Request,
            new HelloMessage(RemoteProtocol.Version, deviceName, AppInfo.PlatformName, keyId is null ? "pair" : "key", keyId, Convert.ToBase64String(clientNonce)),
            RemoteJson.Default.HelloMessage, cancellationToken);
        var hello = await channel.ReadJsonAsync(RemoteFrameType.Response, RemoteJson.Default.HelloReply, cancellationToken);
        var serverNonce = Convert.FromBase64String(hello.Nonce);
        var fingerprintBytes = RemoteCrypto.Utf8(fingerprint);
        if (credentials is RemoteCredentials.DeviceKey key)
        {
            var proof = RemoteCrypto.Proof(key.Key, RemoteCrypto.Utf8("key"), clientNonce, serverNonce, fingerprintBytes, RemoteCrypto.Utf8(key.KeyId));
            await channel.WriteJsonAsync(RemoteFrameType.Request, new ProofMessage(Convert.ToBase64String(proof)), RemoteJson.Default.ProofMessage, cancellationToken);
            await channel.ReadJsonAsync(RemoteFrameType.Response, RemoteJson.Default.AuthReply, cancellationToken);
            return (hello.Device, null);
        }

        var digits = ((RemoteCredentials.Pairing)credentials).Digits;
        var pairingKey = RemoteCrypto.PairingKey(digits, clientNonce, serverNonce);
        var pairProof = RemoteCrypto.Proof(pairingKey, RemoteCrypto.Utf8("pair-client"), clientNonce, serverNonce, fingerprintBytes, RemoteCrypto.Utf8(deviceName));
        await channel.WriteJsonAsync(RemoteFrameType.Request, new ProofMessage(Convert.ToBase64String(pairProof)), RemoteJson.Default.ProofMessage, cancellationToken);
        var paired = await channel.ReadJsonAsync(RemoteFrameType.Response, RemoteJson.Default.AuthReply, cancellationToken);
        if (paired is not { KeyId: { Length: > 0 } newKeyId, Key: { } encodedKey })
        {
            throw new InvalidDataException("The pairing answer has no key.");
        }

        var newKey = Convert.FromBase64String(encodedKey);
        var expected = RemoteCrypto.Proof(pairingKey, RemoteCrypto.Utf8("pair-server"), clientNonce, serverNonce, fingerprintBytes, RemoteCrypto.Utf8(newKeyId), newKey);
        if (!RemoteCrypto.Matches(expected, paired.Proof))
        {
            throw new StorageException(StorageErrorKind.Authentication, F("{0} konnte nicht beweisen, dass es den Kopplungscode kennt – Kopplung abgebrochen.", "{0} could not prove that it knows the pairing code – pairing canceled.", hello.Device));
        }

        return (hello.Device, new RemoteCredentials.DeviceKey(newKeyId, newKey));
    }
}
