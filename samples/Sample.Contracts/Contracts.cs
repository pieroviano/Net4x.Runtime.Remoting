using System;
using System.Collections.Generic;

namespace Sample.Contracts
{
    [Serializable]
    public class Quote
    {
        public string Symbol;
        public decimal Price;
        public DateTime AsOf;
        private string _source = "unset";

        public string Source => _source;
        public void SetSource(string s) => _source = s;
    }

    /// <summary>The client implements this and hands it to the server; the server calls back into it.</summary>
    public interface ITicker
    {
        void OnQuote(Quote quote);
        void OnClosed(string reason);
    }

    public interface IMarketService
    {
        Quote GetQuote(string symbol);
        int Subscribe(ITicker ticker, string symbol);
        void PublishTo(int subscriptionId, decimal price);
        bool TryGetLast(string symbol, out Quote quote);
        void Accumulate(ref decimal running, decimal delta);
        T Echo<T>(T value);
        void Boom(string message);
        string WhoAmI();
    }

    /// <summary>A client-activated type: one instance per client, holding per-client state.</summary>
    public class ShoppingCart : MarshalByRefObject
    {
        private readonly List<string> _items = new();

        // Must be virtual: a non-virtual member on a class contract cannot be intercepted and would
        // run locally on the client. The proxy factory refuses to build a proxy otherwise.
        public virtual string Owner { get; }

        public ShoppingCart() => Owner = "anonymous";
        public ShoppingCart(string owner) => Owner = owner;

        public virtual void Add(string item) => _items.Add(item);
        public virtual int Count => _items.Count;
        public virtual string[] Items => _items.ToArray();
    }
}
