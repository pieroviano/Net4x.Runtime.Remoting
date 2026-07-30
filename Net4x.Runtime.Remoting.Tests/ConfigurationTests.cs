using System;
using System.IO;
using System.Linq;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Lifetime;
using Net4x.Runtime.Remoting.Internal.Config;
using Xunit;

namespace Net4x.Runtime.Remoting.Tests
{
    /// <summary>
    /// The legacy <c>&lt;system.runtime.remoting&gt;</c> configuration section: the durations it
    /// accepts, and what applying a file actually registers.
    /// </summary>
    public class ConfigurationTests : IDisposable
    {
        private readonly string _file = Path.Combine(Path.GetTempPath(), $"net4x-remoting-{Guid.NewGuid():N}.config");

        public ConfigurationTests()
        {
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
            RemotingConfiguration.ResetForTests();
            ChannelServices.ResetForTests();
        }

        public void Dispose()
        {
            ChannelServices.ResetForTests();
            Net4x.Runtime.Remoting.Internal.IdentityTable.ResetForTests();
            RemotingConfiguration.ResetForTests();
            if (File.Exists(_file)) File.Delete(_file);
        }

        // ---------------------------------------------------------------- durations

        [Theory]
        [InlineData("10M", 0, 10, 0)]        // remoting's suffixes: M is minutes, not milliseconds
        [InlineData("30S", 0, 0, 30)]
        [InlineData("2H", 2, 0, 0)]
        [InlineData("45", 0, 0, 45)]         // bare number means seconds
        [InlineData("1.5M", 0, 1, 30)]
        [InlineData("  20S  ", 0, 0, 20)]
        public void ParseTime_reads_the_classic_suffixes(string text, int h, int m, int s)
            => Assert.Equal(new TimeSpan(h, m, s), RemotingConfigFile.ParseTime(text));

        [Fact]
        public void ParseTime_reads_milliseconds_before_minutes()
        {
            // "MS" has to be tested before "M", or 500MS parses as 500 minutes.
            Assert.Equal(TimeSpan.FromMilliseconds(500), RemotingConfigFile.ParseTime("500MS"));
            Assert.Equal(TimeSpan.FromMinutes(500), RemotingConfigFile.ParseTime("500M"));
        }

        [Fact]
        public void ParseTime_is_case_insensitive()
        {
            Assert.Equal(TimeSpan.FromMinutes(5), RemotingConfigFile.ParseTime("5m"));
            Assert.Equal(TimeSpan.FromMilliseconds(5), RemotingConfigFile.ParseTime("5ms"));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void ParseTime_treats_an_absent_value_as_unset(string text)
            => Assert.Null(RemotingConfigFile.ParseTime(text));

        [Theory]
        [InlineData("soon")]
        [InlineData("M")]
        [InlineData("12X")]
        public void ParseTime_rejects_a_value_it_cannot_read(string text)
            => Assert.Throws<RemotingException>(() => RemotingConfigFile.ParseTime(text));

        // ---------------------------------------------------------------- applying a file

        [Fact]
        public void A_configuration_file_registers_its_channel_and_service()
        {
            Write($@"
<configuration>
  <system.runtime.remoting>
    <application name='configured-app'>
      <channels>
        <channel ref='tcp' port='0' />
      </channels>
      <service>
        <wellknown type='{typeof(OrderService).FullName}, {typeof(OrderService).Assembly.GetName().Name}'
                   objectUri='configured.rem' mode='Singleton' />
      </service>
    </application>
  </system.runtime.remoting>
</configuration>");

            RemotingConfiguration.Configure(_file);

            Assert.Equal("configured-app", RemotingConfiguration.ApplicationName);
            Assert.Contains(ChannelServices.RegisteredChannels, c => c is IChannelReceiver);

            var registered = Assert.Single(RemotingConfiguration.GetRegisteredWellKnownServiceTypes());
            Assert.Equal("configured.rem", registered.ObjectUri);
            Assert.Equal(WellKnownObjectMode.Singleton, registered.Mode);
            Assert.Equal(typeof(OrderService), registered.ObjectType);
        }

        [Fact]
        public void A_configuration_file_applies_lifetime_settings()
        {
            var originalLease = LifetimeServices.LeaseTime;
            var originalRenew = LifetimeServices.RenewOnCallTime;
            try
            {
                Write(@"
<configuration>
  <system.runtime.remoting>
    <application>
      <lifetime leaseTime='7M' renewOnCallTime='90S' />
    </application>
  </system.runtime.remoting>
</configuration>");

                RemotingConfiguration.Configure(_file);

                Assert.Equal(TimeSpan.FromMinutes(7), LifetimeServices.LeaseTime);
                Assert.Equal(TimeSpan.FromSeconds(90), LifetimeServices.RenewOnCallTime);
            }
            finally
            {
                LifetimeServices.LeaseTime = originalLease;
                LifetimeServices.RenewOnCallTime = originalRenew;
            }
        }

        [Fact]
        public void A_configuration_file_can_raise_the_filter_level()
        {
            var original = RemotingConfiguration.TypeFilterLevel;
            try
            {
                Write(@"
<configuration>
  <system.runtime.remoting>
    <application>
      <channels>
        <channel ref='tcp' port='0'>
          <serverProviders>
            <formatter ref='binary' typeFilterLevel='Full' />
          </serverProviders>
        </channel>
      </channels>
    </application>
  </system.runtime.remoting>
</configuration>");

                RemotingConfiguration.Configure(_file);

                Assert.Equal(TypeFilterLevel.Full, RemotingConfiguration.TypeFilterLevel);
            }
            finally
            {
                RemotingConfiguration.TypeFilterLevel = original;
            }
        }

        [Fact]
        public void An_unimplemented_channel_says_which_one_and_why()
        {
            Write(@"
<configuration>
  <system.runtime.remoting>
    <application><channels><channel ref='http' /></channels></application>
  </system.runtime.remoting>
</configuration>");

            var ex = Assert.Throws<PlatformNotSupportedException>(() => RemotingConfiguration.Configure(_file));
            Assert.Contains("http", ex.Message);
            Assert.Contains("tcp", ex.Message);      // names what to use instead
            Assert.Contains("ipc", ex.Message);
        }

        [Fact]
        public void An_ipc_channel_can_be_configured_from_a_file()
        {
            var portName = "net4x-config-" + Guid.NewGuid().ToString("N");
            Write($@"
<configuration>
  <system.runtime.remoting>
    <application>
      <channels><channel ref='ipc' portName='{portName}' /></channels>
    </application>
  </system.runtime.remoting>
</configuration>");

            RemotingConfiguration.Configure(_file);

            var channel = Assert.Single(ChannelServices.RegisteredChannels);
            var ipc = Assert.IsType<System.Runtime.Remoting.Channels.Ipc.IpcChannel>(channel);
            Assert.Equal(portName, ipc.PortName);
        }

        [Fact]
        public void An_ipc_channel_without_a_port_name_is_send_only()
        {
            Write(@"
<configuration>
  <system.runtime.remoting>
    <application><channels><channel ref='ipc' /></channels></application>
  </system.runtime.remoting>
</configuration>");

            RemotingConfiguration.Configure(_file);

            var ipc = Assert.IsType<System.Runtime.Remoting.Channels.Ipc.IpcChannel>(
                Assert.Single(ChannelServices.RegisteredChannels));
            Assert.Null(ipc.PortName);
        }

        [Fact]
        public void A_missing_file_and_a_malformed_one_are_both_reported()
        {
            var missing = Path.Combine(Path.GetTempPath(), $"absent-{Guid.NewGuid():N}.config");
            var ex = Assert.Throws<RemotingException>(() => RemotingConfiguration.Configure(missing));
            Assert.Contains(missing, ex.Message);

            Write("<configuration><system.runtime.remoting>");   // truncated on purpose
            Assert.Throws<RemotingException>(() => RemotingConfiguration.Configure(_file));
        }

        [Fact]
        public void A_file_without_the_section_says_so()
        {
            Write("<configuration><appSettings /></configuration>");

            var ex = Assert.Throws<RemotingException>(() => RemotingConfiguration.Configure(_file));
            Assert.Contains("system.runtime.remoting", ex.Message);
        }

        private void Write(string xml) => File.WriteAllText(_file, xml.Trim());
    }
}
