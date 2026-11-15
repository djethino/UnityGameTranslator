namespace UnityGameTranslator.Core
{
    /// <summary>
    /// What the corner says when the translation server holds the queue — the product's own words, held to <c>common/spec/wording.json</c>
    /// (<c>connection.*</c>) by BackendHoldChecks. Two facts, two titles: a server that cannot be reached, and one that was reached and
    /// said nothing in time. The cause under either is <c>Connectivity.Explain</c> of what <c>Classify</c> says.
    /// </summary>
    internal static class ConnectionWords
    {
        public const string UnreachableTitle = "Cannot reach the translation server";
        public const string SilentTitle = "No answer from the translation server";

        /// <summary>The notice when the silence begins: the title, with the wait the client allowed.</summary>
        public static string SilentNotice(string howLong) => SilentTitle + " after " + howLong + ".";
    }
}
