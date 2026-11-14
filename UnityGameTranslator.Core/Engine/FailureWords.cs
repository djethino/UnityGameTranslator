using System.Collections.Generic;
using System.Globalization;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// The sentences of a person about WHY an answer of the AI was refused, from the socle's facts (<see cref="AnswerFault"/>): the product's
    /// own wording (<c>spec/wording.json</c>, <c>answer.*</c>; the three about a placeholder are <see cref="PlaceholderFaultWords"/>). What the
    /// MODEL is told of the same fact is <see cref="AnswerFaults.ModelSentence"/>, and it is what the Failures file keeps.
    /// </summary>
    internal static class AnswerFaultWords
    {
        public const string LabelsLost = "Brackets missing around {labels}";
        public const string LettersAdded = "Extra letters between {first} and {second}: \"{answered}\"";
        public const string ValuesJoined = "Nothing between {first} and {second}. The source has \"{joint}\".";
        public const string TagOrder = "{closing} comes before {opening}";
        public const string TagEmptied = "Nothing between {opening} and {closing}. The source has words there.";

        /// <summary>One fact about an answer of the AI, in a person's words, the tags of the game said as the game writes them (<see cref="AnswerFaults.GameWords"/>).</summary>
        public static string Say(string source, AnswerFault fault) => AnswerFaults.GameWords(source, Own(fault));

        /// <summary>
        /// One fact in a person's words as it stands: for a fact whose tags ARE the game's own (what an edit lost, <see cref="Markup.KeptByEdit"/>),
        /// which no token of ours is in, so nothing is put back.
        /// </summary>
        public static string Own(AnswerFault fault)
        {
            string sentence;
            switch (fault.Kind)
            {
                case AnswerFaultKind.Placeholder:
                    sentence = PlaceholderFaultWords.Say(fault.Placeholder);
                    break;
                case AnswerFaultKind.Brackets:
                    // the same fact as a placeholder count, the bracket being the token
                    sentence = PlaceholderFaultWords.Count.Replace("{token}", "\"" + fault.Bracket + "\"")
                        .Replace("{found}", fault.Found.ToString(CultureInfo.InvariantCulture))
                        .Replace("{expected}", fault.Expected.ToString(CultureInfo.InvariantCulture));
                    break;
                case AnswerFaultKind.Labels:
                    sentence = LabelsLost.Replace("{labels}", string.Join(", ", fault.Labels));
                    break;
                case AnswerFaultKind.LettersAdded:
                    sentence = LettersAdded.Replace("{first}", fault.First).Replace("{second}", fault.Second).Replace("{answered}", fault.Answered);
                    break;
                case AnswerFaultKind.ValuesRunTogether:
                    sentence = ValuesJoined.Replace("{first}", fault.First).Replace("{second}", fault.Second).Replace("{joint}", fault.Joint);
                    break;
                case AnswerFaultKind.TagOutOfOrder:
                    sentence = TagOrder.Replace("{closing}", fault.Closing).Replace("{opening}", fault.Opening);
                    break;
                case AnswerFaultKind.TagEmptied:
                    sentence = TagEmptied.Replace("{opening}", fault.Opening).Replace("{closing}", fault.Closing);
                    break;
                default:
                    sentence = PlaceholderFaultWords.Invented.Replace("{token}", fault.Tag);
                    break;
            }
            return sentence;
        }
    }

    /// <summary>
    /// What the Failures tab tells a person of why a proposal was refused. The reasons are STORED as the sentences the model was told
    /// (<c>translations.json.failures</c>, <c>errors</c>: a file written by an older version holds them too, and is read as it is); a
    /// person reads the site's. So the facts are worked out again from what the file keeps — the text that was asked and the answer that was
    /// refused (<see cref="AnswerFaults.Of"/>) — and a stored sentence that is EXACTLY the model's sentence of one of them is said in the
    /// product's words. Whatever is not (a server's error, an older file's) keeps its text: this never says a thing the file did not.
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

            var site = new Dictionary<string, string>(System.StringComparer.Ordinal);
            foreach (var fault in AnswerFaults.Of(source, attempt.Value))
                site[AnswerFaults.ModelSentence(fault)] = AnswerFaultWords.Say(source, fault);

            foreach (string error in attempt.Errors)
                said.Add(site.TryGetValue(error ?? "", out var persons) ? persons : error);
            return said;
        }
    }
}
