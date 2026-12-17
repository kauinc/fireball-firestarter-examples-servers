using System;

namespace DoofTroop.Wallet
{
    /// <summary>
    /// Player-facing texts for operator wallet reject codes (QTech sends the code as the reject reason).
    /// Unknown reasons keep the previous behaviour so other integrations are unaffected.
    /// </summary>
    public static class OperatorErrorText
    {
        public const string DefaultBetRejected = "Bet placement rejected.";

        private const string ServerError = "Server Error. Please try again. If error persists, please contact support.";

        public static string ForAuthReject(string reason) => reason?.Trim().ToUpperInvariant() switch
        {
            "INVALID_TOKEN" => "Session expired. Please try again.",
            "LOGIN_FAILED" or "UNKNOWN_ERROR" => ServerError,
            _ => reason
        };

        // Every bet text starts with DefaultBetRejected: the client recognises a lock rejection by it.
        // "Insufficient Funds" must keep the word "insufficient": the client opens the deposit menu on it.
        public static string ForBetReject(string reason) => reason?.Trim().ToUpperInvariant() switch
        {
            "INSUFFICIENT_FUNDS" => DefaultBetRejected + " Insufficient Funds.",
            "LIMIT_EXCEEDED" => DefaultBetRejected + " Game play limit exceeded. Please contact support.",
            "ACCOUNT_BLOCKED" => DefaultBetRejected + " Account blocked. Please contact support.",
            "INVALID_TOKEN" => DefaultBetRejected + " Session expired. Please try again.",
            "LOGIN_FAILED" or "REQUEST_DECLINED" or "UNKNOWN_ERROR" => DefaultBetRejected + " " + ServerError,
            _ => DefaultBetRejected
        };
    }
}
