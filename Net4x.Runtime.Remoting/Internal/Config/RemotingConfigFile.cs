using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Channels.Ipc;
using System.Runtime.Remoting.Channels.Tcp;
using System.Runtime.Remoting.Lifetime;
using System.Xml.Linq;

namespace Net4x.Runtime.Remoting.Internal.Config
{
    /// <summary>
    /// Applies a legacy <c>&lt;system.runtime.remoting&gt;</c> configuration section.
    /// </summary>
    /// <remarks>
    /// Parsed directly with <see cref="XDocument"/> rather than through ConfigurationManager section
    /// handlers, which do not exist in the same form off .NET Framework. Unknown attributes are ignored
    /// rather than fatal, matching remoting's own leniency; unsupported features throw with a message
    /// that names the feature.
    /// </remarks>
    internal static class RemotingConfigFile
    {
        public static void Apply(string? filename, bool ensureSecurity)
        {
            var path = filename ?? FindDefaultConfigFile();
            if (path == null)
                throw new RemotingException(
                    "No configuration file was supplied and none could be located for this application.");

            if (!File.Exists(path))
                throw new RemotingException($"Remoting configuration file '{path}' was not found.");

            XDocument doc;
            try
            {
                doc = XDocument.Load(path);
            }
            catch (Exception ex)
            {
                throw new RemotingException($"Remoting configuration file '{path}' is not valid XML.", ex);
            }

            var section = doc.Root?.Element("system.runtime.remoting");
            if (section == null)
                throw new RemotingException(
                    $"'{path}' contains no <system.runtime.remoting> section.");

            foreach (var application in section.Elements("application"))
                ApplyApplication(application, ensureSecurity);
        }

        private static string? FindDefaultConfigFile()
        {
            var entry = Assembly.GetEntryAssembly();
            if (entry?.Location is { Length: > 0 } location)
            {
                var candidate = location + ".config";
                if (File.Exists(candidate)) return candidate;
            }

            // AppDomainSetup.ConfigurationFile does not exist off .NET Framework; the host stashes the
            // same value in AppContext under this key.
            var domainConfig = AppDomain.CurrentDomain.GetData("APP_CONFIG_FILE") as string;
            return !string.IsNullOrEmpty(domainConfig) && File.Exists(domainConfig) ? domainConfig : null;
        }

        private static void ApplyApplication(XElement application, bool ensureSecurity)
        {
            var name = (string?)application.Attribute("name");
            if (!string.IsNullOrEmpty(name)) RemotingConfiguration.ApplicationName = name;

            // Channels first: a service registration needs a receiver channel to publish urls against.
            foreach (var channels in application.Elements("channels"))
                foreach (var channel in channels.Elements("channel"))
                    ApplyChannel(channel, ensureSecurity);

            foreach (var service in application.Elements("service"))
            {
                foreach (var wellknown in service.Elements("wellknown")) ApplyWellKnownService(wellknown);
                foreach (var activated in service.Elements("activated")) ApplyActivatedService(activated);
            }

            foreach (var client in application.Elements("client"))
            {
                var appUrl = (string?)client.Attribute("url");
                foreach (var wellknown in client.Elements("wellknown")) ApplyWellKnownClient(wellknown);
                foreach (var activated in client.Elements("activated")) ApplyActivatedClient(activated, appUrl);
            }

            foreach (var lifetime in application.Elements("lifetime")) ApplyLifetime(lifetime);
        }

        private static void ApplyChannel(XElement channel, bool ensureSecurity)
        {
            var reference = (string?)channel.Attribute("ref");
            var typeName = (string?)channel.Attribute("type");
            var portText = (string?)channel.Attribute("port");
            var name = (string?)channel.Attribute("displayName") ?? (string?)channel.Attribute("name");
            int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port);

            ApplyFormatterOptions(channel);

            if (typeName != null)
            {
                var type = TypeNameHelper.ResolveType(typeName, throwOnError: true)!;
                var instance = (IChannel)Activator.CreateInstance(type)!;
                ChannelServices.RegisterChannel(instance, ensureSecurity);
                return;
            }

            switch (reference?.ToLowerInvariant())
            {
                case null:
                case "tcp":
                    ChannelServices.RegisterChannel(
                        port > 0 ? new TcpChannel(port) : new TcpChannel(), ensureSecurity);
                    return;

                case "ipc":
                    {
                        // portName is the ipc equivalent of port, and a listening ipc channel needs one.
                        var portName = (string?)channel.Attribute("portName");
                        ChannelServices.RegisterChannel(
                            string.IsNullOrEmpty(portName) ? new IpcChannel() : new IpcChannel(portName!),
                            ensureSecurity);
                        return;
                    }

                case "http":
                    throw new PlatformNotSupportedException(
                        "The 'http' channel is not implemented in this build, and is out of scope: SOAP " +
                        "serialization has no supported equivalent off .NET Framework. Use ref=\"tcp\" or " +
                        "ref=\"ipc\", or supply a custom channel with the 'type' attribute.");

                default:
                    throw new RemotingException(
                        $"Unknown channel reference '{reference}'. Use ref=\"tcp\" or the 'type' attribute.");
            }
        }

        /// <summary>Reads typeFilterLevel off the server-side formatter provider, if present.</summary>
        private static void ApplyFormatterOptions(XElement channel)
        {
            var formatter = channel.Elements("serverProviders").Elements("formatter").FirstOrDefault();
            var level = (string?)formatter?.Attribute("typeFilterLevel");
            if (level == null) return;

            Dispatch.ServerDispatcher.DefaultFilterLevel =
                string.Equals(level, "Full", StringComparison.OrdinalIgnoreCase)
                    ? TypeFilterLevel.Full
                    : TypeFilterLevel.Low;
        }

        private static void ApplyWellKnownService(XElement element)
        {
            var type = RequireType(element, "wellknown");
            var objectUri = (string?)element.Attribute("objectUri")
                ?? throw new RemotingException("<wellknown> in a <service> requires an 'objectUri' attribute.");
            var modeText = (string?)element.Attribute("mode") ?? "Singleton";

            var mode = string.Equals(modeText, "SingleCall", StringComparison.OrdinalIgnoreCase)
                ? WellKnownObjectMode.SingleCall
                : WellKnownObjectMode.Singleton;

            RemotingConfiguration.RegisterWellKnownServiceType(type, objectUri, mode);
        }

        private static void ApplyWellKnownClient(XElement element)
        {
            var type = RequireType(element, "wellknown");
            var url = (string?)element.Attribute("url")
                ?? throw new RemotingException("<wellknown> in a <client> requires a 'url' attribute.");
            RemotingConfiguration.RegisterWellKnownClientType(type, url);
        }

        private static void ApplyActivatedService(XElement element)
            => RemotingConfiguration.RegisterActivatedServiceType(RequireType(element, "activated"));

        private static void ApplyActivatedClient(XElement element, string? appUrl)
        {
            var type = RequireType(element, "activated");
            var url = (string?)element.Attribute("url") ?? appUrl
                ?? throw new RemotingException(
                    "<activated> in a <client> requires a 'url', either on the element or on the parent <client>.");
            RemotingConfiguration.RegisterActivatedClientType(type, url);
        }

        private static Type RequireType(XElement element, string elementName)
        {
            var typeName = (string?)element.Attribute("type")
                ?? throw new RemotingException($"<{elementName}> requires a 'type' attribute.");
            return TypeNameHelper.ResolveType(typeName, throwOnError: true)!;
        }

        private static void ApplyLifetime(XElement element)
        {
            if (ParseTime((string?)element.Attribute("leaseTime")) is { } lease)
                LifetimeServices.LeaseTime = lease;
            if (ParseTime((string?)element.Attribute("renewOnCallTime")) is { } renew)
                LifetimeServices.RenewOnCallTime = renew;
            if (ParseTime((string?)element.Attribute("sponsorshipTimeout")) is { } sponsor)
                LifetimeServices.SponsorshipTimeout = sponsor;
            if (ParseTime((string?)element.Attribute("leaseManagerPollTime")) is { } poll)
                LifetimeServices.LeaseManagerPollTime = poll;
        }

        /// <summary>
        /// Parses remoting's suffixed durations: 10M = 10 minutes, 30S = 30 seconds, 2H, 1D, 500MS.
        /// A bare number means seconds.
        /// </summary>
        internal static TimeSpan? ParseTime(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            text = text!.Trim();

            var suffixLength = 0;
            if (text.EndsWith("MS", StringComparison.OrdinalIgnoreCase)) suffixLength = 2;
            else if (text.Length > 0 && "DHMS".IndexOf(char.ToUpperInvariant(text[text.Length - 1])) >= 0) suffixLength = 1;

            var numberPart = text.Substring(0, text.Length - suffixLength);
            if (!double.TryParse(numberPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw new RemotingException($"'{text}' is not a valid remoting time value.");

            var suffix = text.Substring(text.Length - suffixLength).ToUpperInvariant();
            return suffix switch
            {
                "D" => TimeSpan.FromDays(value),
                "H" => TimeSpan.FromHours(value),
                "M" => TimeSpan.FromMinutes(value),
                "S" => TimeSpan.FromSeconds(value),
                "MS" => TimeSpan.FromMilliseconds(value),
                _ => TimeSpan.FromSeconds(value),
            };
        }
    }
}
