using System;
using System.Diagnostics;
using System.Threading;

namespace Net4x.Runtime.Remoting.Internal
{
    /// <summary>Identity of this process, stamped into every <see cref="System.Runtime.Remoting.ObjRef"/>.</summary>
    internal static class RemotingIdentity
    {
        /// <summary>
        /// Unique per process run. Not just the OS pid: pids are recycled, and two runs of the same
        /// service must never be mistaken for one another when an ObjRef outlives a restart.
        /// </summary>
        public static readonly string ProcessId =
            GetPid().ToString() + "-" + Guid.NewGuid().ToString("N").Substring(0, 12);

        private static int GetPid()
        {
#if NET8_0_OR_GREATER
            return Environment.ProcessId;
#else
            using var p = Process.GetCurrentProcess();
            return p.Id;
#endif
        }

        private static long _uriCounter;

        /// <summary>Generates a unique object uri for an MBR that is being marshalled implicitly.</summary>
        public static string NewObjectUri(Type type)
        {
            var n = Interlocked.Increment(ref _uriCounter);
            return $"{type.Name}/{Guid.NewGuid():N}/{n}";
        }
    }

    /// <summary>Parsing helpers for <c>scheme://host:port/objectUri</c> remoting urls.</summary>
    internal static class RemotingUrl
    {
        /// <summary>Splits a url into its channel part and its object uri.</summary>
        public static bool TryParse(string url, out string scheme, out string host, out int port, out string objectUri)
        {
            scheme = host = objectUri = string.Empty;
            port = 0;
            if (string.IsNullOrEmpty(url)) return false;

            var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0) return false;
            scheme = url.Substring(0, schemeEnd).ToLowerInvariant();

            var rest = url.Substring(schemeEnd + 3);
            var slash = rest.IndexOf('/');
            var authority = slash < 0 ? rest : rest.Substring(0, slash);
            objectUri = slash < 0 ? string.Empty : rest.Substring(slash + 1);

            // An IPv6 literal is bracketed and full of colons, so only a colon after the closing
            // bracket separates the port. Anything else keeps the old rightmost-colon rule.
            int colon;
            if (authority.StartsWith("[", StringComparison.Ordinal))
            {
                var close = authority.IndexOf(']');
                colon = close < 0 ? -1 : authority.IndexOf(':', close + 1);
            }
            else
            {
                colon = authority.LastIndexOf(':');
            }

            if (colon >= 0)
            {
                host = authority.Substring(0, colon);
                int.TryParse(authority.Substring(colon + 1), out port);
            }
            else
            {
                host = authority;
            }
            return host.Length > 0;
        }

        /// <summary>The object uri portion of a full url, or the input unchanged if it has no scheme.</summary>
        public static string? GetObjectUri(string? url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            return TryParse(url!, out _, out _, out _, out var objectUri) ? objectUri : url;
        }

        /// <summary>The <c>scheme://host:port</c> prefix of a full url.</summary>
        public static string? GetChannelUri(string? url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            if (!TryParse(url!, out var scheme, out var host, out var port, out _)) return null;
            return port > 0 ? $"{scheme}://{host}:{port}" : $"{scheme}://{host}";
        }

        public static string Combine(string channelUri, string objectUri)
            => channelUri.TrimEnd('/') + "/" + objectUri.TrimStart('/');
    }
}
