using System;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Channels.Tcp;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace Net4x.Runtime.Remoting.Tests
{
    /// <summary>
    /// TLS on the tcp channel. The transport is stream-based, so this is a layer underneath everything
    /// else — these tests are the ordinary remoting tests with a handshake in front of them.
    /// </summary>
    public sealed class TlsChannelTests : IDisposable
    {
        private readonly X509Certificate2 _certificate = SelfSigned("localhost");

        public TlsChannelTests()
        {
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
            RemotingConfiguration.ResetForTests();
            ChannelServices.ResetForTests();
            RemotingConfiguration.AllowAssembly(typeof(Order).Assembly);
        }

        public void Dispose()
        {
            ChannelServices.ResetForTests();
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
            RemotingConfiguration.ResetForTests();
            _certificate.Dispose();
        }

        /// <summary>
        /// A certificate SChannel will actually serve. A key created in memory has to be round-tripped
        /// through a PFX on Windows before the platform will use it for a server handshake.
        /// </summary>
        private static X509Certificate2 SelfSigned(string commonName)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(
                $"CN={commonName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

            request.CertificateExtensions.Add(
                new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));

            var subjectAlternativeName = new SubjectAlternativeNameBuilder();
            subjectAlternativeName.AddDnsName(commonName);
            request.CertificateExtensions.Add(subjectAlternativeName.Build());

            using var created = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

            var pfx = created.Export(X509ContentType.Pfx, "t");
#if NET9_0_OR_GREATER
            return X509CertificateLoader.LoadPkcs12(pfx, "t", X509KeyStorageFlags.Exportable);
#else
            return new X509Certificate2(pfx, "t", X509KeyStorageFlags.Exportable);
#endif
        }

        private (TcpServerChannel server, int port) StartSecureServer()
        {
            var server = new TcpServerChannel("tls-server", 0)
            {
                Security = TcpChannelSecurity.ForServer(_certificate),
            };
            ChannelServices.RegisterChannel(server, false);
            return (server, server.Port);
        }

        private static IOrderService Connect(int port, TcpChannelSecurity clientSecurity, string objectUri)
        {
            var client = new TcpClientChannel("tls-client", null) { Security = clientSecurity };
            ChannelServices.RegisterChannel(client, false);

            RemotingConfiguration.RegisterWellKnownServiceType(
                typeof(OrderService), objectUri, WellKnownObjectMode.Singleton);

            return (IOrderService)RemotingServices.Connect(
                typeof(IOrderService), $"tcp://localhost:{port}/{objectUri}");
        }

        [Fact]
        public void A_call_crosses_an_encrypted_connection()
        {
            var (_, port) = StartSecureServer();
            var service = Connect(port, TcpChannelSecurity.ForClientWithoutValidation(), "tls-basic.rem");

            Assert.Equal(7, service.Add(3, 4));
            Assert.Equal("ab", service.Concat("a", "b"));
        }

        [Fact]
        public void A_graph_and_an_exception_survive_the_handshake()
        {
            var (_, port) = StartSecureServer();
            var service = Connect(port, TcpChannelSecurity.ForClientWithoutValidation(), "tls-graph.rem");

            var order = service.Get(5);
            Assert.Equal(5, order.Id);
            Assert.Equal(42.50m, order.Total);

            var ex = Assert.Throws<InvalidOperationException>(() => service.Fail("tls failure"));
            Assert.Equal("tls failure", ex.Message);
        }

        /// <summary>
        /// The half of TLS that matters most here: a client that checks identity refuses a certificate
        /// it cannot chain. If this passed, `AllowAnyServerCertificate` would be meaningless.
        /// </summary>
        [Fact]
        public void A_validating_client_refuses_an_untrusted_certificate()
        {
            var (_, port) = StartSecureServer();
            var service = Connect(port, TcpChannelSecurity.ForClient("localhost"), "tls-validated.rem");

            var ex = Assert.Throws<RemotingConnectionException>(() => service.Add(1, 2));
            Assert.Contains("TLS negotiation", ex.Message);
            Assert.Contains("ForClientWithoutValidation", ex.Message);
        }

        /// <summary>A plaintext client and a TLS server cannot talk, and must not appear to.</summary>
        [Fact]
        public void A_plaintext_client_cannot_reach_a_secured_server()
        {
            var (_, port) = StartSecureServer();
            var service = Connect(port, TcpChannelSecurity.None, "tls-plaintext.rem");

            Assert.ThrowsAny<RemotingException>(() => service.Add(1, 2));
        }

        [Fact]
        public void Plaintext_is_still_the_default()
        {
            Assert.False(TcpChannelSecurity.None.IsSecure);
            Assert.False(new TcpClientChannel().Security.IsSecure);
            Assert.False(new TcpServerChannel(0).Security.IsSecure);
            Assert.False(new TcpChannel(0).Security.IsSecure);
        }

        [Fact]
        public void Settings_reject_what_they_cannot_use()
        {
            Assert.Throws<ArgumentNullException>(() => TcpChannelSecurity.ForServer(null));
            Assert.Throws<ArgumentNullException>(() => TcpChannelSecurity.ForClient(null));
            Assert.Throws<ArgumentNullException>(() => TcpChannelSecurity.ForClient(""));
        }

        /// <summary>
        /// Pooling by host:port alone would hand a TLS caller the plaintext connection another caller
        /// opened first, silently dropping the protection they asked for. The key carries the mode, so
        /// the two are different endpoints.
        /// </summary>
        [Fact]
        public void A_secure_and_a_plaintext_endpoint_are_pooled_separately()
        {
            var (_, port) = StartSecureServer();

            var secure = TcpConnectionPool.Get("localhost", port, TcpChannelSecurity.ForClientWithoutValidation());
            var again = TcpConnectionPool.Get("localhost", port, TcpChannelSecurity.ForClientWithoutValidation());

            Assert.Equal(secure.Id, again.Id);   // same endpoint and mode: one pooled connection

            var plaintext = TcpConnectionPool.Get("localhost", port);
            Assert.NotEqual(secure.Id, plaintext.Id);
        }
    }
}
