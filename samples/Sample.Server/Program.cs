using System;
using System.Collections.Generic;
using System.Runtime.Remoting;
using System.Runtime.Remoting.Channels;
using System.Runtime.Remoting.Channels.Tcp;
using System.Threading;
using Sample.Contracts;

namespace Sample.Server
{
    public class MarketService : MarshalByRefObject, IMarketService
    {
        private static int _nextSubscription = 1;
        private readonly Dictionary<int, (ITicker Ticker, string Symbol)> _subscriptions = new();
        private readonly Dictionary<string, Quote> _last = new();

        public Quote GetQuote(string symbol)
        {
            var quote = new Quote
            {
                Symbol = symbol,
                Price = 100.25m,
                AsOf = new DateTime(2026, 7, 29, 9, 30, 0, DateTimeKind.Utc),
            };
            quote.SetSource("server");
            _last[symbol] = quote;
            return quote;
        }

        public int Subscribe(ITicker ticker, string symbol)
        {
            // `ticker` arrived as an ObjRef pointing back at the client. Calling it sends a request
            // in the reverse direction over the connection the client already opened.
            var id = _nextSubscription++;
            _subscriptions[id] = (ticker, symbol);
            ticker.OnQuote(GetQuote(symbol));
            return id;
        }

        public void PublishTo(int subscriptionId, decimal price)
        {
            if (!_subscriptions.TryGetValue(subscriptionId, out var sub)) return;
            var quote = new Quote { Symbol = sub.Symbol, Price = price, AsOf = DateTime.UtcNow };
            quote.SetSource("push");
            sub.Ticker.OnQuote(quote);
        }

        public bool TryGetLast(string symbol, out Quote quote) => _last.TryGetValue(symbol, out quote);

        public void Accumulate(ref decimal running, decimal delta) => running += delta;

        public T Echo<T>(T value) => value;

        public void Boom(string message) => throw new InvalidOperationException(message);

        public string WhoAmI() => "server-pid-" + Environment.ProcessId;
    }

    public static class Program
    {
        public static int Main(string[] args)
        {
            var port = args.Length > 0 ? int.Parse(args[0]) : 9800;

            var channel = new TcpServerChannel("sample", port);
            ChannelServices.RegisterChannel(channel, ensureSecurity: false);

            RemotingConfiguration.RegisterWellKnownServiceType(
                typeof(MarketService), "market.rem", WellKnownObjectMode.Singleton);

            // Client-activated: each client gets its own cart instance.
            RemotingConfiguration.RegisterActivatedServiceType(typeof(ShoppingCart));

            RemotingConfiguration.AllowAssembly(typeof(Quote).Assembly);

            Console.WriteLine($"READY {channel.Port}");
            Console.Out.Flush();

            // Run until interrupted. Reading stdin is not usable here: when the process is launched
            // without an attached console, ReadLine returns EOF immediately and the server would exit
            // the moment it became ready.
            var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
            stop.Wait();

            ChannelServices.UnregisterChannel(channel);
            return 0;
        }
    }
}
