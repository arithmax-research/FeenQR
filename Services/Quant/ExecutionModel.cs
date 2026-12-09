#nullable enable

namespace QuantResearchAgent.Services.Quant;

/// <summary>
/// Shared execution cost, slippage, lot-rounding, and short-borrow model modeled on Fincept's
/// algo_engine/ExecutionModel.h so backtests and paper/live simulation apply identical fill math.
/// </summary>
public sealed record ExecutionCostModel(
    double CommissionPct = 0.0005,
    double CommissionPerUnit = 0.0,
    double CommissionPerOrder = 0.0,
    double MinCommission = 0.0,
    double MaxCommission = double.MaxValue,
    double BuyTaxPct = 0.0,
    double SellTaxPct = 0.0,
    double SlippageBps = 5.0,
    double AtrSlippageFraction = 0.0,
    double BorrowPctAnnual = 1.0,
    double LotSize = 0.0)
{
    public static ExecutionCostModel UsEquity { get; } = new(
        CommissionPct: 0.0005,
        SlippageBps: 5.0,
        LotSize: 1.0);

    public static ExecutionCostModel IndiaEquity { get; } = new(
        CommissionPct: 0.0003,
        SellTaxPct: 0.001,
        SlippageBps: 5.0,
        LotSize: 1.0);

    public static ExecutionCostModel Crypto { get; } = new(
        CommissionPct: 0.001,
        SlippageBps: 8.0,
        LotSize: 0.0);

    public static ExecutionCostModel ZeroCost { get; } = new(
        CommissionPct: 0.0,
        SlippageBps: 0.0,
        BorrowPctAnnual: 0.0,
        LotSize: 0.0);

    /// <summary>
    /// Computes adverse fill price. Limit orders (e.g. resting Take-Profit) receive zero slippage.
    /// Market and resting Stop orders receive adverse bps + ATR slippage.
    /// </summary>
    public double ComputeFillPrice(double rawPrice, bool isBuy, bool isLimitOrder, double atr = 0.0)
    {
        if (rawPrice <= 0) return 0;
        if (isLimitOrder) return rawPrice;

        double bpsSlip = rawPrice * (Math.Max(0.0, SlippageBps) / 10_000.0);
        double atrSlip = Math.Max(0.0, AtrSlippageFraction) * Math.Max(0.0, atr);
        double totalSlip = bpsSlip + atrSlip;

        return isBuy
            ? rawPrice + totalSlip
            : Math.Max(1e-8, rawPrice - totalSlip);
    }

    public double ComputeCommission(double quantity, double fillPrice)
    {
        if (quantity <= 0 || fillPrice <= 0) return 0;
        double raw = (quantity * fillPrice * Math.Max(0.0, CommissionPct))
                     + (quantity * Math.Max(0.0, CommissionPerUnit))
                     + Math.Max(0.0, CommissionPerOrder);
        if (raw <= 0) return 0;
        return Math.Clamp(raw, Math.Max(0.0, MinCommission), Math.Max(MinCommission, MaxCommission));
    }

    public double ComputeStatutoryTax(double quantity, double fillPrice, bool isBuy)
    {
        if (quantity <= 0 || fillPrice <= 0) return 0;
        double rate = isBuy ? Math.Max(0.0, BuyTaxPct) : Math.Max(0.0, SellTaxPct);
        return quantity * fillPrice * rate;
    }

    public double ComputeTotalFees(double quantity, double fillPrice, bool isBuy) =>
        ComputeCommission(quantity, fillPrice) + ComputeStatutoryTax(quantity, fillPrice, isBuy);

    public double RoundQuantity(double rawQuantity)
    {
        if (rawQuantity <= 0 || !double.IsFinite(rawQuantity)) return 0;
        if (LotSize <= 0) return rawQuantity;
        return Math.Floor(rawQuantity / LotSize) * LotSize;
    }

    public double MaxAffordableQty(double availableCash, double execPrice, double atr = 0.0, bool isBuy = true)
    {
        if (availableCash <= 0 || execPrice <= 0) return 0;
        double fillPrice = ComputeFillPrice(execPrice, isBuy, isLimitOrder: false, atr);
        if (fillPrice <= 0) return 0;

        double taxRate = isBuy ? Math.Max(0.0, BuyTaxPct) : Math.Max(0.0, SellTaxPct);
        double unitDenom = (fillPrice * (1.0 + Math.Max(0.0, CommissionPct) + taxRate)) + Math.Max(0.0, CommissionPerUnit);
        if (unitDenom <= 0) return 0;

        double fixedHeadroom = availableCash - Math.Max(0.0, CommissionPerOrder);
        if (fixedHeadroom <= 0) return 0;

        double estQty = fixedHeadroom / unitDenom;
        double qty = RoundQuantity(estQty);

        // Guard against MinCommission pushing total cost slightly over availableCash
        while (qty > 0)
        {
            double totalCost = (qty * fillPrice) + ComputeTotalFees(qty, fillPrice, isBuy);
            if (totalCost <= availableCash + 1e-6) return qty;

            if (LotSize > 0)
            {
                qty -= LotSize;
            }
            else
            {
                double excess = totalCost - availableCash;
                double shrink = (excess / fillPrice) + 1e-9;
                qty = Math.Max(0, qty - shrink);
                if ((qty * fillPrice) + ComputeTotalFees(qty, fillPrice, isBuy) > availableCash + 1e-6)
                    return 0;
                return qty;
            }
        }

        return 0;
    }

    public double ComputeBorrowCost(double shortNotional, int holdingDays = 1)
    {
        if (shortNotional <= 0 || holdingDays <= 0 || BorrowPctAnnual <= 0) return 0;
        return shortNotional * (BorrowPctAnnual / 100.0) * (holdingDays / 365.0);
    }
}
