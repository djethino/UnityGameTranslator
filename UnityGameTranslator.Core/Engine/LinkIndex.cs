using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// What the sentences that cite a term SHOW, worked out once and kept on the line
    /// (<see cref="TranslationEntry.ShownText"/>), and which sentences cite which term.
    ///
    /// 🔴 **A link is read when something changes, never when a text is looked up.** The file holds
    /// <c>Pas assez de [!g*0] !</c> and a link to « Star Coin »; the screen shows the sentence with
    /// the term written as the link asks (<see cref="LinkReading"/>: the form, else the term's own
    /// translation, else what it read when it was set, never a hole and never the marker). That
    /// text is computed at three moments and no other:
    ///  · a file is loaded (<see cref="Rebuild"/>);
    ///  · a line is added, edited, replaced or removed (<see cref="LineChanged"/>): the line itself if
    ///    it cites, and every sentence that cites IT — a term whose written form changes changes the
    ///    sentences at once, with no model;
    ///  · nothing else. No frame, no timer, no search: a lookup reads a string.
    ///
    /// 🔴 **ONE writer of <see cref="TranslationEntry.ShownText"/>: this class.** It is derived, so it
    /// is never written into a file, a request or a hash (the writers write <c>Value</c>), and a copy
    /// of a line does not carry it. A check reads the source for any other assignment.
    ///
    /// ⚠ **A file of the format 1 costs nothing**: a line with no links is not looked at again once
    /// seen, the index of a v1 file is empty, and the one cost left is a null test per line at load.
    ///
    /// ⚠ The case of a letter is the caller's (the socle holds no case mapping, and a machine's
    /// culture is not Unicode's): two functions are handed in. Pure by contract — no Unity, no clock,
    /// no thread of its own. The caller holds the cache's lock around every call, as around every
    /// write to the cache.
    /// </summary>
    public sealed class LinkIndex
    {
        private static readonly Regex Marker = new Regex(LineMarkers.LinkPattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly Func<string, string> _upperFirst;
        private readonly Func<string, string> _lowerFirst;
        private readonly Action<string> _say;

        // term key → the sentences that cite it; sentence key → the terms it cites.
        private readonly Dictionary<string, HashSet<string>> _citedBy = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _cites = new Dictionary<string, string[]>(StringComparer.Ordinal);

        /// <param name="upperFirst">Capitalises the first letter of a text; null when there is none (the text is then shown as the form is written, and said).</param>
        /// <param name="lowerFirst">The same, lowering it.</param>
        /// <param name="say">Where a diagnostic goes, once per distinct event; null in a check that does not read them.</param>
        public LinkIndex(Func<string, string> upperFirst, Func<string, string> lowerFirst, Action<string> say = null)
        {
            _upperFirst = upperFirst;
            _lowerFirst = lowerFirst;
            _say = say;
        }

        /// <summary>How many sentences cite a term — what a file of the format 1 makes zero.</summary>
        public int CitingSentences => _cites.Count;

        /// <summary>The sentences whose LINKS name this line as their term (a copy; empty when none). Not « cited » in the site's word: that is a text whose SOURCE contains the term — and not « used in », which also counts the templates (<see cref="EditorEdit.UsedIn"/>).</summary>
        public List<string> SentencesLinkingTo(string termKey)
            => _citedBy.TryGetValue(termKey, out var set) ? new List<string>(set) : new List<string>();

        /// <summary>
        /// A whole file at once: every line that cites is registered and read. A line that does not cite
        /// shows its own words — its <see cref="TranslationEntry.ShownText"/> is cleared, since the instance
        /// may have been read before (a merge hands back lines of the cache it replaces).
        /// </summary>
        public void Rebuild(IDictionary<string, TranslationEntry> store)
        {
            _citedBy.Clear();
            _cites.Clear();
            if (store == null) return;

            foreach (var kvp in store)
            {
                var line = kvp.Value;
                if (line == null) continue;
                if (line.Fields == null || line.Fields.Links == null)
                {
                    if (line.ShownText != null) line.ShownText = null;
                    continue;
                }
                Register(kvp.Key, line);
                line.ShownText = Show(kvp.Key, line, store);
            }
        }

        /// <summary>
        /// A line was added, edited, replaced or removed (<paramref name="key"/>). Its own reading is made
        /// again if it cites, and so is that of every sentence that cites it.
        /// </summary>
        /// <returns>The keys whose shown text is not what it was — what the screen and the indexes of what
        /// is shown must be told. Empty when nothing moved.</returns>
        public List<string> LineChanged(IDictionary<string, TranslationEntry> store, string key)
        {
            var moved = new List<string>();
            if (store == null || key == null) return moved;

            Unregister(key);
            if (store.TryGetValue(key, out var line) && line != null)
            {
                if (line.Fields != null && line.Fields.Links != null)
                {
                    Register(key, line);
                    Refresh(store, key, line, moved);
                }
                else if (line.ShownText != null)
                {
                    line.ShownText = null;
                    moved.Add(key);
                }
            }

            if (_citedBy.TryGetValue(key, out var citing))
            {
                foreach (string sentenceKey in new List<string>(citing))
                {
                    if (sentenceKey == key) continue;
                    if (store.TryGetValue(sentenceKey, out var sentence) && sentence != null)
                        Refresh(store, sentenceKey, sentence, moved);
                }
            }
            return moved;
        }

        private void Refresh(IDictionary<string, TranslationEntry> store, string key, TranslationEntry line, List<string> moved)
        {
            string now = Show(key, line, store);
            if (!string.Equals(now, line.ShownText, StringComparison.Ordinal))
            {
                line.ShownText = now;
                moved.Add(key);
            }
        }

        private void Register(string sentenceKey, TranslationEntry line)
        {
            var terms = new List<string>();
            foreach (var link in line.Fields.Links)
            {
                if (string.IsNullOrEmpty(link.To)) continue;
                if (!terms.Contains(link.To)) terms.Add(link.To);
                if (!_citedBy.TryGetValue(link.To, out var set))
                    _citedBy[link.To] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(sentenceKey);
            }
            _cites[sentenceKey] = terms.ToArray();
        }

        private void Unregister(string sentenceKey)
        {
            if (!_cites.TryGetValue(sentenceKey, out var terms)) return;
            foreach (string term in terms)
            {
                if (!_citedBy.TryGetValue(term, out var set)) continue;
                set.Remove(sentenceKey);
                if (set.Count == 0) _citedBy.Remove(term);
            }
            _cites.Remove(sentenceKey);
        }

        /// <summary>
        /// The sentence with each <c>[!g*N]</c> replaced by what its link reads. Null when the words hold
        /// no marker (there is nothing to resolve: the line shows its own words).
        ///
        /// ⚠ A marker with no link of that number belongs to a file the socle's writer rules refuse. It is
        /// shown as nothing — neither a hole's worth of text nor the marker — and said once.
        /// </summary>
        public string Show(string key, TranslationEntry line, IDictionary<string, TranslationEntry> store)
        {
            string words = line.Value;
            if (string.IsNullOrEmpty(words) || line.Fields == null || line.Fields.Links == null) return null;
            if (words.IndexOf("[!g*", StringComparison.Ordinal) < 0) return null;

            var links = line.Fields.Links;
            bool any = false;
            string shown = Marker.Replace(words, match =>
            {
                any = true;
                int n = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (n >= links.Count)
                {
                    Say("link.no-link", key + "#" + n, $"[Links] '{Cut(key)}' has a marker {match.Value} and no link {n}: shown as nothing.");
                    return string.Empty;
                }

                var link = links[n];
                var read = LinkReading.Read(link, term => EntryOf(store, term), _upperFirst, _lowerFirst);

                if (read.Source == LinkSource.Was)
                    Say("link.term-gone", key + "→" + link.To, $"[Links] '{Cut(key)}' cites '{Cut(link.To)}', which has gone or says nothing: the last known writing is shown.");
                else if (read.Source == LinkSource.Key)
                    Say("link.term-gone-no-was", key + "→" + link.To, $"[Links] '{Cut(key)}' cites '{Cut(link.To)}', which has gone, and the link kept no writing: the term's key is shown.");
                if (read.CaseNotApplied)
                    Say("link.case", key + "#" + n, $"[Links] '{Cut(key)}' asks for a case ('{link.Case}') this reader could not apply: the term is shown as written.");
                return read.Text;
            });
            return any ? shown : null;
        }

        private static TranslationLine? EntryOf(IDictionary<string, TranslationEntry> store, string key)
        {
            if (store == null || !store.TryGetValue(key, out var entry) || entry == null) return null;
            return entry.ToLine();
        }

        private void Say(string topic, string eventKey, string message)
        {
            if (_say != null && DiagnosticOnce.First(topic, eventKey)) _say(message);
        }

        private static string Cut(string text) => text != null && text.Length > 40 ? text.Substring(0, 40) + "…" : text;
    }
}
