using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Tools;

namespace Data;

// How a fee is charged. A wire value in every instrument header: never renumber.
[RegisterJson]
public enum FeeType : byte
{
    PerContract = 0,   // Rate is dollars per contract, whatever the contract quotes in
    BasisPoints = 1,   // Rate is basis points of the fill's dollar value (forex venues and their clearers)
}

/// One fee: how it is charged and its rate. Read per fill on the hot path. 9 bytes, packed: the header has 44 bytes for three
/// (see Spec.md "Fees").
[StructLayout(LayoutKind.Sequential, Pack = 1)]
[RegisterJson]
public struct Fee
{
    public double Rate;        // @0: dollars, or basis points; negative is a rebate
    public FeeType FeeType;    // @8

    /// One contract's fee at this fill, in dollars, given one contract's dollar value at the fill price.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly double GetCost(double contractValue) => FeeType == FeeType.BasisPoints ? Rate * 0.0001 * Math.Abs(contractValue) : Rate;
}

// What a product costs to trade: the whole of <server>/Fees/<exchange> <root>.fees, static JSON. The server reads it once, as
// the product's first header is published, and stamps it on every header of that exchange and root but a spread's (see Spec.md "Fees").
[RegisterJson]
public struct Fees()
{
    public String8 Exchange;
    public String8 Root;
    public Fee ClearingFee;        // the clearing fee
    public Fee ExchangeMakerFee;   // the exchange's fee when our order was the passive one
    public Fee ExchangeTakerFee;   // the exchange's fee when our order took liquidity

    public override string ToString() => Json.Serialize(this);
}
