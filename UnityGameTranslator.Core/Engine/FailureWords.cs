using System.Collections.Generic;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// What the Failures tab tells a person of why a proposal was refused. The reasons are STORED as the sentences the model was told
    /// (<c>translations.json.failures</c>, <c>errors</c>: a file written by an older version holds them too, and is read as it is); a
    /// person reads the site's (<c>placeholder.*</c> of the shared wording, <see cref="PlaceholderFaultWords"/>). So the facts are worked
    /// out again from what the file keeps — the text that was asked and the answer that was refused — and a stored sentence that is EXACTLY
    /// the model's sentence of one of them is said in the site's. Whatever is not (a server's error, the markup, the brackets and letters
    /// only a model is held to) keeps its text: this never says a thing the file did not.
    /// Pure by contract (linked by Core.Checks).
    /// </summary>
    internal static class FailureWords
    {
        /// <param name="source">The text that was asked, as the line keeps it (the key).</param>
        public static List<string> Lines(string source, FailedAttempt attempt)
        {
            var said = new List<string>();
            if (attempt?.Errors == null) return said;
            // An empty answer is every fault to the judge of a model and none to that of a person (it is a capture): its stored words stand
            if (string.IsNullOrEmpty(attempt.Value) || string.IsNullOrEmpty(source))
            {
                said.AddRange(attempt.Errors);
                return said;
            }

            // The judge saw the text with its markup lifted into placeholders, and the answer as the model gave it
            var site = new Dictionary<string, string>(System.StringComparer.Ordinal);
            foreach (var fault in Placeholders.EditFaults(Backends.Prepare(source).ToSend, attempt.Value))
                site[Placeholders.ModelSentence(fault)] = PlaceholderFaultWords.Say(fault);

            foreach (string error in attempt.Errors)
                said.Add(site.TryGetValue(error ?? "", out var persons) ? persons : error);
            return said;
        }
    }
}
