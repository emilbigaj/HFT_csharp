using System;
using System.Collections.Generic;

namespace Data;

/// The tightest bid and offer there is for an instrument: on each side its own book's best, or what a chain of calendars and outrights
/// makes of it, whichever is better (see Spec.md "Implied quote"). Prices, never ticks: a spread and its legs can tick differently. A
/// side's quantity is the least that any book on its chain holds at its best price; 0 is no price.
public readonly record struct ImpliedQuote(double BidPrice, int BidQuantity, double AskPrice, int AskQuantity)
{
    public double MidPrice => (BidPrice + AskPrice) * 0.5;
}

/// The books an instrument's ImpliedQuote can come from. Selling an outright turns its contract into cash, and selling a calendar turns
/// its long month into its short one, so each book links two contracts, or a contract and cash, at a price. The bid is the most that
/// selling the instrument fetches along any chain of links, the offer the least that buying it costs. Never changed once built, so any
/// thread may ask it. Building it allocates, asking it does not. Cold path, though a strategy may ask it on its thread: about a microsecond.
internal sealed class ImpliedNetwork
{
    private const int s_cashNode = 0;              // what an outright is sold for; the contracts are the nodes after it, from 1
    private const double s_tickTolerance = 1e-6;   // in ticks: a chain has to be better by more than this, as adding prices up is off by far less

    /// One book: selling it turns FromNode into ToNode. UnitRatio takes its prices to the asked instrument's unit: a calendar in basis points has legs in percent.
    private readonly record struct Link(Instrument Instrument, int FromNode, int ToNode, double UnitRatio);

    /// The best chain found to a node: what it fetches in all, the least any of its links holds, and the node before; quantity 0 is none yet.
    private readonly record struct Chain(double Price, int Quantity, int PreviousNode);

    public readonly int SpreadsCount;     // the spreads this process had built by then: with more, it is out of date
    private readonly Instrument _instrument;
    private readonly int _toNode;         // what selling the instrument turns node 1 into
    private readonly int _nodesCount;
    private readonly Link[] _links;       // nearest first, so that a chain is mostly found in one round

    /// Every book linked to the instrument, however far, from the spreads built so far.
    public ImpliedNetwork(Instrument instrument, int spreadsCount)
    {
        // Step 1: what the instrument is between: a calendar its two months, any other its own contract and cash
        SpreadsCount = spreadsCount;
        _instrument = instrument;
        List<Instrument> outrights = instrument is Spread { IsCalendar: true } calendar ? [calendar.Long, calendar.Short] : [instrument];
        _toNode = outrights.Count == 2 ? 2 : s_cashNode;

        // Step 2: the book of each contract, and of each calendar it is in, whose other month then joins the contracts
        List<Link> links = [];
        for (int outrightIndex = 0; outrightIndex < outrights.Count; outrightIndex++)
        {
            Instrument outright = outrights[outrightIndex];
            links.Add(NewLink(outright, outrightIndex + 1, s_cashNode));
            foreach (Spread spread in outright.Spreads)
            {
                if (!spread.IsCalendar)
                    continue;
                bool isLongMonth = spread.Long == outright;
                Instrument otherMonth = spread.GetOtherLeg(outright);
                int otherMonthIndex = outrights.IndexOf(otherMonth);
                bool isAdded = otherMonthIndex >= 0 && otherMonthIndex < outrightIndex;   // with its other month
                if (isAdded)
                    continue;
                if (otherMonthIndex < 0)
                {
                    otherMonthIndex = outrights.Count;
                    outrights.Add(otherMonth);
                }
                links.Add(isLongMonth ? NewLink(spread, outrightIndex + 1, otherMonthIndex + 1) : NewLink(spread, otherMonthIndex + 1, outrightIndex + 1));
            }
        }
        _nodesCount = outrights.Count + 1;
        _links = [.. links];
    }

    private Link NewLink(Instrument instrument, int fromNode, int toNode)
    {
        double displayFactor = _instrument.Definition.DisplayFactor;
        double linkDisplayFactor = instrument.Definition.DisplayFactor;
        return new Link(instrument, fromNode, toNode, UnitRatio: linkDisplayFactor == displayFactor ? 1 : displayFactor / linkDisplayFactor);
    }

    /// The instrument's implied quote from the books getTopOfBook reads; false when a side has no chain at all. No allocation.
    public bool TryGetQuote(Func<Instrument, Quote> getTopOfBook, out ImpliedQuote impliedQuote)
    {
        // Step 1: every book's own best prices now
        Span<ImpliedQuote> linkQuotes = stackalloc ImpliedQuote[_links.Length];
        for (int linkIndex = 0; linkIndex < _links.Length; linkIndex++)
        {
            Quote topOfBook = getTopOfBook(_links[linkIndex].Instrument);
            double unitRatio = _links[linkIndex].UnitRatio;
            linkQuotes[linkIndex] = new ImpliedQuote(topOfBook.BidPrice * unitRatio, topOfBook.Bid.Quantity, topOfBook.AskPrice * unitRatio, topOfBook.Ask.Quantity);
        }

        // Step 2: selling the instrument is its bid, buying it its offer
        Chain bidChain = GetBestChain(linkQuotes, isSelling: true);
        Chain askChain = GetBestChain(linkQuotes, isSelling: false);
        impliedQuote = new ImpliedQuote(bidChain.Price, bidChain.Quantity, -askChain.Price, askChain.Quantity);
        return bidChain.Quantity > 0 && askChain.Quantity > 0;
    }

    // The chain that fetches the most for selling the instrument, or for buying it (its cost, negative); quantity 0 when there is none.
    private Chain GetBestChain(ReadOnlySpan<ImpliedQuote> linkQuotes, bool isSelling)
    {
        // Step 1: only node 1 is reached
        Span<Chain> chains = stackalloc Chain[_nodesCount];   // by node
        chains.Fill(new Chain(double.NegativeInfinity, 0, -1));
        chains[1] = new Chain(0, int.MaxValue, -1);

        // Step 2: every link both ways, until none makes a chain better. A chain visits a node once, so that takes no more rounds than there are nodes
        double priceTolerance = s_tickTolerance * _instrument.TickSize;
        bool _isImproved = true;
        for (int roundIndex = 0; _isImproved && roundIndex < _nodesCount; roundIndex++)
        {
            _isImproved = false;
            for (int linkIndex = 0; linkIndex < _links.Length; linkIndex++)
            {
                // Selling the link's book fetches its bid, buying it costs its offer
                ref readonly Link link = ref _links[linkIndex];
                ref readonly ImpliedQuote linkQuote = ref linkQuotes[linkIndex];
                int sellingNode = isSelling ? link.FromNode : link.ToNode;
                int buyingNode = isSelling ? link.ToNode : link.FromNode;
                _isImproved |= TryExtendChain(chains, sellingNode, buyingNode, linkQuote.BidPrice, linkQuote.BidQuantity, priceTolerance);
                _isImproved |= TryExtendChain(chains, buyingNode, sellingNode, -linkQuote.AskPrice, linkQuote.AskQuantity, priceTolerance);
            }
        }
        return chains[_toNode];
    }

    // The chain to node carried on to nextNode, if that fetches more than the best one there. Why not back to a node it has been at: books that
    // disagree for a moment would pay for going round and round.
    private static bool TryExtendChain(Span<Chain> chains, int node, int nextNode, double price, int quantity, double priceTolerance)
    {
        Chain chain = chains[node];
        if (chain.Quantity == 0 || quantity == 0)
            return false;
        double nextPrice = chain.Price + price;
        if (nextPrice <= chains[nextNode].Price + priceTolerance || IsOnChain(chains, node, nextNode))
            return false;
        chains[nextNode] = new Chain(nextPrice, Math.Min(quantity, chain.Quantity), node);
        return true;
    }

    // Whether the chain to node has been at otherNode.
    private static bool IsOnChain(ReadOnlySpan<Chain> chains, int node, int otherNode)
    {
        for (int chainNode = node; chainNode >= 0; chainNode = chains[chainNode].PreviousNode)
        {
            if (chainNode == otherNode)
                return true;
        }
        return false;
    }
}
