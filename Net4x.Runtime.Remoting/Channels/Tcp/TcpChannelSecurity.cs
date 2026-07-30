using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace System.Runtime.Remoting.Channels.Tcp
{
    /// <summary>
    /// TLS settings for a tcp channel. The default is no encryption, matching .NET Framework.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The transport is stream-based, so this is genuinely a layer: a <see cref="SslStream"/> wrapped
    /// around the socket before <c>FramedConnection</c> ever sees it. Nothing above the transport knows
    /// or cares.
    /// </para>
    /// <para>
    /// .NET Framework's tcp channel had <c>secure="true"</c>, which meant SSPI/Negotiate — Windows
    /// authentication, not TLS. That has no portable equivalent, so this is deliberately different and
    /// deliberately named differently: a server certificate, and the ordinary certificate validation
    /// every other .NET client does. See docs/deviations.md.
    /// </para>
    /// </remarks>
    public sealed class TcpChannelSecurity
    {
        /// <summary>Plaintext, as .NET Framework's tcp channel was by default.</summary>
        public static TcpChannelSecurity None { get; } = new();

        private TcpChannelSecurity() { }

        /// <summary>The certificate a server channel presents. Required for a listening channel.</summary>
        public X509Certificate2? ServerCertificate { get; private set; }

        /// <summary>
        /// The name a client requires the server's certificate to match. Defaults to the host in the
        /// url, which is what an ordinary TLS client checks.
        /// </summary>
        public string? TargetHost { get; private set; }

        /// <summary>
        /// Accepts any server certificate. For a self-signed certificate in a closed deployment.
        /// </summary>
        /// <remarks>
        /// This turns off the half of TLS that establishes *who* you are talking to, leaving only
        /// encryption. It is a deliberate, named, opt-in setting rather than a validation callback that
        /// returns true, because the latter is the single most common way TLS gets silently disabled.
        /// </remarks>
        public bool AllowAnyServerCertificate { get; private set; }

        /// <summary>Protocol versions to offer. Defaults to whatever the OS considers current.</summary>
        public SslProtocols Protocols { get; private set; } = SslProtocols.None;

        public bool IsSecure => ServerCertificate != null || TargetHost != null || AllowAnyServerCertificate;

        /// <summary>Settings for a channel that listens: it needs a certificate to present.</summary>
        public static TcpChannelSecurity ForServer(X509Certificate2 certificate, SslProtocols protocols = SslProtocols.None)
        {
            if (certificate == null) throw new ArgumentNullException(nameof(certificate));
            return new TcpChannelSecurity { ServerCertificate = certificate, Protocols = protocols };
        }

        /// <summary>Settings for a channel that calls out: it needs a name to expect.</summary>
        public static TcpChannelSecurity ForClient(string targetHost, SslProtocols protocols = SslProtocols.None)
        {
            if (string.IsNullOrEmpty(targetHost)) throw new ArgumentNullException(nameof(targetHost));
            return new TcpChannelSecurity { TargetHost = targetHost, Protocols = protocols };
        }

        /// <summary>
        /// Settings for a client that will not check the server's identity. Encryption without
        /// authentication: use only where the endpoint is reached some other trusted way.
        /// </summary>
        public static TcpChannelSecurity ForClientWithoutValidation(SslProtocols protocols = SslProtocols.None)
            => new() { AllowAnyServerCertificate = true, Protocols = protocols };

        internal Stream AuthenticateAsClient(Stream inner, string host)
        {
            var ssl = AllowAnyServerCertificate
                ? new SslStream(inner, leaveInnerStreamOpen: false, static (_, _, _, _) => true)
                : new SslStream(inner, leaveInnerStreamOpen: false);

            try
            {
                ssl.AuthenticateAsClient(TargetHost ?? host, null, Protocols, checkCertificateRevocation: false);
                return ssl;
            }
            catch (Exception ex)
            {
                ssl.Dispose();
                throw new RemotingConnectionException(
                    $"TLS negotiation with '{TargetHost ?? host}' failed: {ex.Message}. The server's certificate " +
                    "must be valid for that name, or the client must opt out with " +
                    "TcpChannelSecurity.ForClientWithoutValidation().", ex);
            }
        }

        internal Stream AuthenticateAsServer(Stream inner)
        {
            if (ServerCertificate == null)
                throw new RemotingException(
                    "This channel is configured for TLS but has no server certificate. Build its settings " +
                    "with TcpChannelSecurity.ForServer(certificate).");

            var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
            try
            {
                ssl.AuthenticateAsServer(ServerCertificate, clientCertificateRequired: false, Protocols,
                    checkCertificateRevocation: false);
                return ssl;
            }
            catch (Exception ex)
            {
                ssl.Dispose();
                throw new RemotingConnectionException($"TLS negotiation with a client failed: {ex.Message}.", ex);
            }
        }
    }
}
