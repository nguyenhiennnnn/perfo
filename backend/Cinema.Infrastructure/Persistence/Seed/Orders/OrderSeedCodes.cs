namespace Cinema.Infrastructure.Persistence.Seed.Orders;

internal static class OrderSeedCodes
{
    public const string OnlineConfirmedTier = "DEMOCONF01";
    public const string OnlineConfirmedImax = "DEMOCONF02";
    public const string OnlineExpired = "DEMOEXPR01";
    public const string OnlineCancelled = "DEMOCNCL01";
    public const string ShowtimeCancelled = "DEMOCNCL02";
    public const string PartialRefund = "DEMOREFP01";
    public const string CounterCash = "DEMOCASH01";
    public const string CounterMixed = "DEMOMIXD01";
    public const string CounterComboOnly = "DEMOCMBO01";
    public const string OnlineComboOnly = "DEMOCMBO02";
    public const string CheckedIn = "DEMOCHKN01";
    public const string PendingHold = "DEMOPEND01";
    public const string SplitGateway = "DEMOSPLT01";
    public const string ShowtimeCancelledCashPending = "DEMOCNCL03";
    public const string ShowtimeCancelledCashRefunded = "DEMOCNCL04";
    public const string EventPastCheckedIn = "DEMOEVNT01";
    public const string EventPastNoShow = "DEMOEVNT02";
    public const string EventPastCancelled = "DEMOEVNT03";
    public const string EventUpcomingConfirmed = "DEMOEVNT04";
    public const string EventUpcomingPending = "DEMOEVNT05";
    public const string EventUpcomingExpired = "DEMOEVNT06";
    public const string RoomChangeDuePending = "DEMORMCH01";
    public const string RoomChangeDueRefunded = "DEMORMCH02";
    public const string RoomChangeDueVoided = "DEMORMCH03";
    public const string MemberActivePlus = "DEMOMEMB01";
    public const string MemberQueuedRefunded = "DEMOMEMB02";
    public const string MemberActiveMax = "DEMOMEMB03";
    public const string MemberQueuedPlus = "DEMOMEMB04";
    public const string MemberExpiredPlus = "DEMOMEMB05";
    public const string MemberRefundedQuarter = "DEMOMEMB06";
    public const string MemberExpiredLite = "DEMOMEMB07";
    public const string FreeTicketPending = "DEMOFREE01";
    public const string FreeTicketPastCheckedIn = "DEMOFREE02";
    public const string FreeTicketUpcoming = "DEMOFREE03";
    public const string ExchangeOriginalEqual = "DEMOEXCH01";
    public const string ExchangeEqual = "DEMOEXCH02";
    public const string ExchangeOriginalUpgrade = "DEMOEXCH03";
    public const string ExchangeUpgrade = "DEMOEXCH04";
    public const string ComboPartialPickup = "DEMOCMBO03";

    private static readonly string[] All =
    [
        OnlineConfirmedTier,
        OnlineConfirmedImax,
        OnlineExpired,
        OnlineCancelled,
        ShowtimeCancelled,
        PartialRefund,
        CounterCash,
        CounterMixed,
        CounterComboOnly,
        OnlineComboOnly,
        CheckedIn,
        PendingHold,
        SplitGateway,
        ShowtimeCancelledCashPending,
        ShowtimeCancelledCashRefunded,
        EventPastCheckedIn,
        EventPastNoShow,
        EventPastCancelled,
        EventUpcomingConfirmed,
        EventUpcomingPending,
        EventUpcomingExpired,
        RoomChangeDuePending,
        RoomChangeDueRefunded,
        RoomChangeDueVoided,
        MemberActivePlus,
        MemberQueuedRefunded,
        MemberActiveMax,
        MemberQueuedPlus,
        MemberExpiredPlus,
        MemberRefundedQuarter,
        MemberExpiredLite,
        FreeTicketPending,
        FreeTicketPastCheckedIn,
        FreeTicketUpcoming,
        ExchangeOriginalEqual,
        ExchangeEqual,
        ExchangeOriginalUpgrade,
        ExchangeUpgrade,
        ComboPartialPickup,
    ];

    public static int Sequence(string orderCode) => Array.IndexOf(All, orderCode) + 1;

    public static string GatewayTransactionId(string orderCode, int index = 0) =>
        (14_000_000 + Sequence(orderCode) * 10 + index).ToString();
}

internal static class OrderSeedCombos
{
    public const string Solo = "Combo Solo";
    public const string Couple = "Combo Couple";
    public const string Premium = "Combo Premium";
    public const string Family = "Combo Gia Đình";
    public const string Caramel = "Combo Caramel";
}
