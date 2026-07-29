using System;
using System.Collections.Generic;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Activation;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Channels.Tcp;
using System.Threading;
using Sample.Contracts;

namespace Sample.Client
{
    /// <summary>
    /// A client-side callback sink. It derives from MarshalByRefObject, so passing it to the server
    /// marshals a reference rather than a copy — and the server's calls come back over the connection
    /// this process already opened. No client-side listening port is involved.
    /// </summary>
    public class Ticker : MarshalByRefObject, ITicker
    {
        public readonly List<Quote> Quotes = new();
        public string ClosedReason;
        public readonly ManualResetEventSlim Received = new(false);

        public void OnQuote(Quote quote)
        {
            lock (Quotes) Quotes.Add(quote);
            Received.Set();
        }

        public void OnClosed(string reason) => ClosedReason = reason;
    }

    public static class Program
    {
        private static int _failures;

        private static void Check(string name, bool condition, string detail = null)
        {
            if (condition) { Console.WriteLine($"  PASS  {name}"); return; }
            _failures++;
            Console.WriteLine($"  FAIL  {name}{(detail == null ? "" : " -- " + detail)}");
        }

        public static int Main(string[] args)
        {
            var port = args.Length > 0 ? int.Parse(args[0]) : 9800;
            var url = $"tcp://localhost:{port}/market.rem";

            // A client channel only. Note there is no server channel here at all — callbacks still work.
            ChannelServices.RegisterChannel(new TcpClientChannel("sample-client", null), ensureSecurity: false);
            RemotingConfiguration.AllowAssembly(typeof(Quote).Assembly);
            RemotingConfiguration.RegisterActivatedClientType(typeof(ShoppingCart), $"tcp://localhost:{port}");

            var market = (IMarketService)RemotingServices.Connect(typeof(IMarketService), url);

            Console.WriteLine("Cross-process remoting sample");
            Console.WriteLine($"  server: {url}");
            Console.WriteLine();

            // ---- basic call + DTO round trip
            var quote = market.GetQuote("ACME");
            Check("simple call returns a value", quote != null && quote.Symbol == "ACME");
            Check("decimal survives the wire", quote.Price == 100.25m, quote.Price.ToString());
            Check("DateTime survives with its Kind",
                quote.AsOf == new DateTime(2026, 7, 29, 9, 30, 0, DateTimeKind.Utc) &&
                quote.AsOf.Kind == DateTimeKind.Utc);
            Check("private field round-trips", quote.Source == "server", quote.Source);

            // ---- the call really left this process
            var who = market.WhoAmI();
            Check("call executed in the server process",
                who != "server-pid-" + Environment.ProcessId, who);

            // ---- out parameters
            Check("out parameter comes back", market.TryGetLast("ACME", out var last) && last.Symbol == "ACME");

            // ---- ref parameters
            decimal running = 10m;
            market.Accumulate(ref running, 5.5m);
            Check("ref parameter comes back", running == 15.5m, running.ToString());

            // ---- generics
            Check("generic method (string)", market.Echo("gen") == "gen");
            Check("generic method (int)", market.Echo(7) == 7);

            // ---- exception marshalling
            try
            {
                market.Boom("planned failure");
                Check("server exception propagates", false, "no exception thrown");
            }
            catch (InvalidOperationException ex)
            {
                Check("server exception propagates with type and message", ex.Message == "planned failure");
            }

            // ---- THE CALLBACK TEST: server -> client, over the client's own outbound connection
            var ticker = new Ticker();
            var subscription = market.Subscribe(ticker, "ACME");
            Check("subscribe returned an id", subscription > 0);
            Check("server called back into the client during Subscribe",
                ticker.Received.Wait(TimeSpan.FromSeconds(5)) && ticker.Quotes.Count >= 1);

            ticker.Received.Reset();
            market.PublishTo(subscription, 123.75m);
            var pushed = ticker.Received.Wait(TimeSpan.FromSeconds(5));
            Check("server pushed a later callback", pushed);
            lock (ticker.Quotes)
            {
                Check("callback carried the pushed payload",
                    pushed && ticker.Quotes[ticker.Quotes.Count - 1].Price == 123.75m,
                    pushed ? ticker.Quotes[ticker.Quotes.Count - 1].Price.ToString() : "no callback");
            }

            // ---- client-activated object: per-client state on the server
            var cart = RemotingActivator.CreateInstance<ShoppingCart>("basket-owner");
            cart.Add("apple");
            cart.Add("pear");
            Check("client-activated object keeps per-client state", cart.Count == 2, cart.Count.ToString());
            Check("client-activated constructor argument was honoured", cart.Owner == "basket-owner", cart.Owner);

            var otherCart = RemotingActivator.CreateInstance<ShoppingCart>("other");
            Check("each activation is a distinct instance", otherCart.Count == 0, otherCart.Count.ToString());

            Console.WriteLine();
            Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : $"{_failures} CHECK(S) FAILED");
            return _failures == 0 ? 0 : 1;
        }
    }
}
