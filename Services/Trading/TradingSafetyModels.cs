#nullable enable

namespace QuantResearchAgent.Services.Trading;

public enum OrderSide
{
    Buy,
    Sell
}

public enum OrderType
{
    Market,
    Limit,
    Stop,
    StopLimit
}

public enum OrderSource
{
    Ticket,
    Agent,
    Workflow,
    Algo,
    Script,
    WorkflowExit,
    AlgoExit
}

public enum ExecutionMode
{
    Auto,
    SemiAuto
}

public enum ApprovalDecisionKind
{
    Place,
    Queue,
    Refuse
}

public enum ReduceOnlyStatus
{
    No,
    Yes,
    Unknown
}

public enum PendingOrderStatus
{
    Pending,
    Approved,
    Rejected,
    Expired,
    CancelledByKillSwitch
}

public sealed record UnifiedOrderRequest(
    string AccountId,
    string Symbol,
    OrderSide Side,
    OrderType Type,
    double Quantity,
    double Price,
    string PriceCurrency,
    OrderSource Source,
    bool IsDerivative = false,
    bool IsLiveAccount = false,
    string? Exchange = null,
    string? ClientOrderId = null);

public sealed record RiskLimitsConfig(
    string LimitsCurrency = "USD",
    double MaxOrderNotional = 100_000,
    double MaxPositionNotional = 250_000,
    double MaxDailyLoss = 10_000,
    int MaxOpenPositions = 25,
    double MaxOrderQty = 10_000_000,
    double MaxNotionalMultipleOfBuyingPower = 10.0);

public sealed record OpenPositionInfo(
    string Symbol,
    double SignedQuantity,
    double MarketPrice,
    string Currency);

public sealed record AccountRiskSnapshot(
    string AccountId,
    bool IsLive,
    double BuyingPower,
    string LimitsCurrency,
    Dictionary<string, double> DayPnlByCurrency,
    List<OpenPositionInfo> OpenPositions,
    Dictionary<string, double> FxRatesToLimitsCurrency,
    bool SettingsReadable = true);

public sealed record RiskCheckResult(
    bool Allowed,
    bool IsPositionReducing,
    string? RefusalCode,
    string? Reason,
    double ConvertedNotional,
    double ConvertedDayPnl);

public sealed record OrderApprovalDecision(
    ApprovalDecisionKind Kind,
    OrderSource EffectiveSource,
    string? Reason = null);

public sealed record DeploymentRiskLimits(
    double MaxDrawdownPct = 10.0,
    int MaxTradesPerDay = 50,
    TimeOnly? WindowStart = null,
    TimeOnly? WindowEnd = null,
    bool RegularSessionOnly = true,
    bool FlattenOnStop = true);

public sealed class PendingOrderRecord
{
    public string Id { get; init; } = string.Empty;
    public UnifiedOrderRequest Order { get; init; } = default!;
    public ReduceOnlyStatus ReduceOnly { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; }
    public DateTimeOffset ExpiresAtUtc { get; init; }
    public PendingOrderStatus Status { get; set; } = PendingOrderStatus.Pending;
    public string? ResolutionNote { get; set; }
}

public sealed record OrderSubmitResult(
    bool Accepted,
    ApprovalDecisionKind Disposition,
    string? BrokerOrderId = null,
    string? PendingId = null,
    string? RefusalCode = null,
    string? Message = null);

public sealed record KillSwitchAccountResult(
    string AccountId,
    bool Executed,
    bool Skipped,
    int PendingRejectedCount,
    int OpenOrdersCancelledCount,
    int PositionsClosedCount,
    string? Reason = null);

public sealed record SafetyAuditEntry(
    DateTimeOffset TimestampUtc,
    string AccountId,
    string Action,
    string? Symbol,
    string? Code,
    string Detail);
