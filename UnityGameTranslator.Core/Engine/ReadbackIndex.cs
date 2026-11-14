using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using UnityGameTranslator.Common;
using static UnityGameTranslator.Core.TextNormalization;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// "Is this text one of OUR translations coming back?" — the anti-loop device that stops a
    /// string on screen from being learnt as a new source line.
    ///
    /// 🔴 **Why it exists.** The game reads a component back and hands us what it shows. Once we
    /// have written a translation into it, what it shows is ours — and without this index it
    /// looks like fresh source text: queued, translated again (target → target), stored under a
    /// target-language key, published to everybody. Every gate asks here first.
    ///
    /// Four indexes, two per side:
    ///
    /// | | exact (<c>target</c>) | decoration-insensitive (<c>readback</c>) |
    /// |---|---|---|
    /// | what it holds | every translated value, in the key shape (line endings, numbers as slots, trailing whitespace trimmed) | the same values through <see cref="NormalizeForReadbackMatch"/>: tags dropped, numbers and slots collapsed, lowercased |
    /// | what it catches | the value handed back as written | the value re-formatted by the game — a slot re-filled, a colour tag added — which the exact form misses |
    ///
    /// ⚠ **Only a REAL translation is indexed.** A value equal to its key (unchanged output, or a
    /// frame whose only difference is a tag) is the source text itself; indexing it would let the
    /// gate refuse genuine source text — measured on the bench, that single guard took one game
    /// from 42 wrong matches down to zero.
    ///
    /// 🔴 **The game's side and the mod's own interface are SEPARATE, and it took an argument to get
    /// right.** One shared index let a mod-interface translation mark a GAME text as already
    /// translated: the line was never queued, never captured, and simply absent from the file that
    /// gets published — with nothing to say why, since the interface file does not travel with the
    /// translation. A game's register is not this tool's; a menu label is not dialogue. Splitting
    /// them is safe because the read-back each guards against is confined to its own side: a game
    /// reads back what a GAME component displays, and our labels are written by our own code into
    /// our own components.
    ///
    /// ⚠ **Presented strings are a third thing.** The RTL pipeline composes a DISPLAY form (shaped,
    /// mirrored, with glyphs named by our own font assets in the private-use area) out of a logical
    /// string. Two consequences: the display form must be refused like any translation of ours,
    /// and whoever resolves a displayed text back to the cache must recover the LOGICAL truth
    /// first — without that map the in-game editor resolved a shaped display back to a shaped KEY
    /// and offered to save it (found by the user: an Arabic key in the text editor, decision D8).
    /// A typewriter frame or a concat step of such a string comes back as a FRAGMENT, which no
    /// whole-string index recognises — but a fragment holding one of our private codepoints can
    /// be nothing but ours, so the presented strings are kept whole, bounded, and searched.
    ///
    /// ⚠ **State, not impurity**: no Unity, no disk, no clock. The log is injected and left null
    /// in a check that does not read it. Linked by tests/UnityGameTranslator.Core.Checks, where
    /// the SEQUENCES are replayed — a right answer here is only ever right at a moment: after an
    /// index, before a clear, on the side that was asked.
    ///
    /// Moved out of TranslatorCore on 2026-09-11 (step 6t of analyse/plan-prealables-couches.md),
    /// verbatim: same code, same comments, same answers. The public statics of TranslatorCore that
    /// callers name (<c>IsAlreadyTargetText</c>, <c>RegisterPresentedText</c>…) are a façade over
    /// one instance of this.
    /// </summary>
    public sealed class ReadbackIndex
    {
        /// <summary>Where the "not queued, this is ours" lines go — once per text. Left null in a check that does not read them.</summary>
        public Action<string> Debug { get; set; }

        // The texts already said not queued: once per text, never a count of the first ten.
        private readonly HashSet<string> _skipLogged = new HashSet<string>(StringComparer.Ordinal);

        private sealed class Side
        {
            // Reverse cache: all translated values (to detect already-translated text)
            public readonly ConcurrentDictionary<string, byte> Target = new ConcurrentDictionary<string, byte>();

            // Decoration-insensitive form of the same translated values. The exact reverse cache above
            // misses a whole family: games that build text from templates re-format their slots when they
            // read a component back — {0} becomes 3, or <color=#F4FF58>3</color>. What comes back is OUR
            // translation wearing a decoration we never produced, so it looks like new source text and
            // gets re-translated, drifting on each round trip and polluting the cache with target-language
            // keys. Comparing on a decoration-insensitive form recognises it, synchronously, with no delay.
            // See analyse/readback-substitution-fr-keys-analysis.md.
            public readonly ConcurrentDictionary<string, byte> Readback = new ConcurrentDictionary<string, byte>();

            // Each line of a translated value of several lines, in the decoration-insensitive form.
            // ⚠ Asked ONLY by a text being cut into lines (TextRouter.Lines), never by the gate: a
            // translation keeping a word of the source on a line of its own would otherwise mark
            // that word as translated everywhere.
            public readonly ConcurrentDictionary<string, byte> Lines = new ConcurrentDictionary<string, byte>();

            public void Clear() { Target.Clear(); Readback.Clear(); Lines.Clear(); }
        }

        private readonly Side _game = new Side();
        private readonly Side _ownUi = new Side();
        private Side Of(bool ownUi) => ownUi ? _ownUi : _game;

        // Presented strings that carry private-use codepoints (glyphs named by our font assets),
        // kept whole: a typewriter frame or a concat step of one comes back as a FRAGMENT of the
        // presented string, which no normalized whole-string index can recognise — and a fragment
        // holding one of our private codepoints can be nothing but ours.
        private readonly List<string> _presentedWithPrivate = new List<string>();
        private const int PresentedWithPrivateMax = 4096;

        // Presented (shaped) form → the LOGICAL string it was composed from. The refuse-to-learn
        // set says "this is ours"; only this map can say "and HERE is its truth" — without it the
        // in-game editor resolved a shaped display back to a shaped KEY and offered to save it
        // (found by the user: an Arabic key in the text editor).
        // 🔴 Keyed loosely (NormalizeForReadbackMatch sets numbers aside), so the form registered is
        // kept beside its logical text: a displayed text whose NUMBERS differ is not that form. Two
        // level counters, "13/25" beside "25/50": the game's own write of the first (read back and
        // appended to) was taken for our presentation of the second, left as it was, and drawn
        // backwards ("52/13") until a sweep put it right — then the game wrote it again (2026-10-03).
        // 🔴 And one form PER WAY OF WRITING ITS DIGITS (DigitOrder), not one per key (2026-10-04):
        // the same translation is written with its digits as read on one component ("400",
        // presented logically — the mod's own window among them) and reversed on another ("004",
        // TMP's flag reverses the whole string as it draws). Kept as one entry, the last write won,
        // and the other form, its numbers no longer the same, was not known as ours: the in-game
        // editor took a shaped text for a key again. Bounded: a counter changing its numbers
        // replaces its own form, as before.
        private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, KeyValuePair<string, string>>> _presentedToLogical =
            new ConcurrentDictionary<string, ConcurrentDictionary<string, KeyValuePair<string, string>>>();

        // The same, EXACTLY, for a presented form too short for the decoration-insensitive key
        // (NormalizeForReadbackMatch wants a run of letters): a line of one-glyph conjuncts — "ष्ट
        // ट्ठ द्म" shaped is one private codepoint per word — or a short right-to-left word. Matched
        // as written only: a form only our presentation produces cannot be met by chance, which
        // is what the length threshold guards the loose key against. Without it such a text was
        // never known as ours (a copy of a template drew nothing, 2026-10-02).
        private readonly ConcurrentDictionary<string, string> _presentedExact =
            new ConcurrentDictionary<string, string>();

        /// <summary>How many exact translated values one side holds — for the load log.</summary>
        public int TargetCount(bool ownUi) => Of(ownUi).Target.Count;

        /// <summary>How many decoration-insensitive forms one side holds — for the load log.</summary>
        public int ReadbackCount(bool ownUi) => Of(ownUi).Readback.Count;

        /// <summary>
        /// Forget everything the GAME's file taught: both of its indexes, the presented map, and the
        /// log budget. Called when that file is (re)read — or could not be, since an index kept
        /// beside an EMPTY cache goes on answering about a file that could not be read.
        /// </summary>
        public void ClearGame()
        {
            _game.Clear();
            _presentedToLogical.Clear();
            _presentedExact.Clear();
            _sourceOfTarget.Clear();
            lock (_skipLogged) _skipLogged.Clear();
        }

        /// <summary>
        /// Forget what the INTERFACE's file taught, and nothing of the game's. A language set aside
        /// leaves its translations in here otherwise, answering about a file they left.
        /// </summary>
        public void ClearOwnUi()
        {
            _ownUi.Clear();
        }

        /// <summary>Whether the text carries one of the codepoints our font assets name their glyphs by.</summary>
        public static bool HasPrivateGlyphCodepoint(string text)
        {
            foreach (char c in text)
                if (c >= TextShaping.PrivateGlyphs.First && c <= TextShaping.PrivateGlyphs.Last) return true;
            return false;
        }

        /// <summary>A text holding one of our private glyph codepoints, found inside a string we presented.</summary>
        private bool IsFragmentOfPresentedText(string text)
        {
            if (!HasPrivateGlyphCodepoint(text)) return false;
            string probe = text.Trim();
            if (probe.Length == 0) return false;
            lock (_presentedWithPrivate)
            {
                foreach (string presented in _presentedWithPrivate)
                    if (presented.IndexOf(probe, StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        /// <summary>
        /// Register a PRESENTED string — one the RTL pipeline composed for display — as our own
        /// output, together with the logical string it came from. Every gate
        /// (<see cref="IsAlreadyTarget"/>: the scanner, the getters, the setter prefixes)
        /// then refuses to learn from it, and everything that resolves a DISPLAYED text back to
        /// the cache recovers the logical truth first — a shaped form must never be queued to
        /// the AI, cached as a source text, or written to translations.json (decision D8).
        /// </summary>
        public void RegisterPresented(string presented, string logical)
        {
            if (string.IsNullOrEmpty(presented)) return;
            // 🔴 A text the presentation left as it was holds nothing of ours. The presenter passes
            // the GAME's own texts too (a word-broken Thai label, a game's list of languages): kept
            // here, such a text read as "already our translation" — not queued for translation,
            // and counted by the font notice as translated text (Thai letters reported as missing
            // Arabic ones, 2026-10-02). A translation the same as its display form is recognised
            // by its own index (Target); this registry is for forms only the presentation makes.
            if (string.Equals(presented, logical, StringComparison.Ordinal)) return;
            if (HasPrivateGlyphCodepoint(presented))
            {
                lock (_presentedWithPrivate)
                {
                    if (_presentedWithPrivate.Count >= PresentedWithPrivateMax) _presentedWithPrivate.RemoveAt(0);
                    _presentedWithPrivate.Add(presented);
                }
            }
            string n = NormalizeForReadbackMatch(presented);
            if (n == null)
            {
                if (!string.IsNullOrEmpty(logical) && !string.Equals(presented, logical, StringComparison.Ordinal))
                    _presentedExact[presented] = PresentedLogical(logical) ?? logical;
                return;
            }
            // The GAME's index: the RTL presentation pass runs on the game's components and skips
            // ours outright (RtlPresenter checks IsOwnUI), so nothing shaped here
            // ever belongs to the interface.
            _game.Readback.TryAdd(n, 0);
            if (!string.IsNullOrEmpty(logical) && !string.Equals(presented, logical, StringComparison.Ordinal))
            {
                // Two stages in a row (shaped by a font's tables, THEN turned right-to-left): the
                // "logical" handed here is the first stage's output, itself registered — the
                // readback must reach the translation's own text, never a stage in between.
                string deeper = PresentedLogical(logical);
                var forms = _presentedToLogical.GetOrAdd(n, _ => new ConcurrentDictionary<string, KeyValuePair<string, string>>(StringComparer.Ordinal));
                forms[DigitOrder(presented, logical)] =new KeyValuePair<string, string>(presented, deeper ?? logical);
            }
        }

        /// <summary>
        /// How a presented form writes the digits of its logical text, run by run: "S" as written,
        /// "R" reversed (a whole-string reversal at draw time), "?" otherwise — what tells two
        /// presentations of one translation apart, whatever its numbers are.
        /// </summary>
        internal static string DigitOrder(string presented, string logical)
        {
            var shown = DigitRuns(presented);
            var written = DigitRuns(logical);
            var order = new System.Text.StringBuilder(shown.Count);
            for (int k = 0; k < shown.Count; k++)
            {
                string w = k < written.Count ? written[k] : null;
                if (w == null) order.Append('?');
                else if (shown[k] == w && Reverse(w) == w) order.Append('-');   // "7", "44": either way
                else if (shown[k] == w) order.Append('S');
                else if (shown[k] == Reverse(w)) order.Append('R');
                else order.Append('?');
            }
            return order.ToString();
        }

        private static List<string> DigitRuns(string text)
        {
            var runs = new List<string>();
            for (int i = 0; i < text.Length;)
            {
                if (!TextShaping.UnicodeInfo.IsDigit(text[i])) { i++; continue; }
                int start = i;
                while (i < text.Length && TextShaping.UnicodeInfo.IsDigit(text[i])) i++;
                runs.Add(text.Substring(start, i - start));
            }
            return runs;
        }

        private static string Reverse(string s)
        {
            var chars = s.ToCharArray();
            Array.Reverse(chars);
            return new string(chars);
        }

        /// <summary>The logical string behind a presented one, or null when the text is not ours.</summary>
        public string PresentedLogical(string displayed)
        {
            if (string.IsNullOrEmpty(displayed)) return null;
            string n = NormalizeForReadbackMatch(displayed);
            if (n == null) return _presentedExact.TryGetValue(displayed, out var exact) ? exact : null;
            if (!_presentedToLogical.TryGetValue(n, out var forms)) return null;
            foreach (var entry in forms.Values)
                if (SameNumbers(entry.Key, displayed)) return entry.Value;
            return null;
        }

        /// <summary>Whether two texts carry the same digits, run for run, in the same order — the decorations aside.</summary>
        internal static bool SameNumbers(string a, string b)
        {
            int i = 0, j = 0;
            while (true)
            {
                while (i < a.Length && !TextShaping.UnicodeInfo.IsDigit(a[i])) i++;
                while (j < b.Length && !TextShaping.UnicodeInfo.IsDigit(b[j])) j++;
                if (i >= a.Length || j >= b.Length) return i >= a.Length && j >= b.Length;
                while (i < a.Length && j < b.Length && TextShaping.UnicodeInfo.IsDigit(a[i]) && TextShaping.UnicodeInfo.IsDigit(b[j]))
                {
                    if (a[i] != b[j]) return false;
                    i++; j++;
                }
                // One run ended before the other: different numbers.
                if ((i < a.Length && TextShaping.UnicodeInfo.IsDigit(a[i])) || (j < b.Length && TextShaping.UnicodeInfo.IsDigit(b[j]))) return false;
            }
        }

        /// <summary>
        /// Index a produced translation for decoration-insensitive recognition.
        /// Only entries whose value is a REAL translation are indexed: when the normalized value
        /// equals the normalized key, the "translation" is the source text itself (unchanged output,
        /// or a typewriter frame whose only difference is a tag). Indexing those would let the gate
        /// refuse genuine source text — measured on the bench, that single guard took one game from
        /// 42 wrong matches down to zero.
        /// </summary>
        private void IndexReadback(string key, string value, bool ownUi)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value)) return;
            string nv = NormalizeForReadbackMatch(value);
            if (nv == null) return;
            string nk = NormalizeForReadbackMatch(key);
            if (nk != null && string.Equals(nk, nv, StringComparison.Ordinal)) return;
            Of(ownUi).Readback.TryAdd(nv, 0);
        }

        /// <summary>
        /// Record one translated value in its own side's reverse indexes, so the text can be
        /// recognised as OUR output if it comes back — exactly, or wearing a decoration.
        ///
        /// 🔴 **Its own side.** This is not storage, it is the anti-loop device that stops a string
        /// on screen from being learnt as a new source — and it must not reach across: a mod
        /// interface translation marking a GAME text as "already translated" removes that line from
        /// the file that gets published, and the interface file does not travel with it, so nothing
        /// downstream could ever show the cause.
        /// </summary>
        /// <param name="normalizeNumbers">Whether numbers are lifted into slots (the <c>normalize_numbers</c> setting): the exact index holds the KEY shape.</param>
        public void Index(string key, string value, bool ownUi, bool normalizeNumbers)
        {
            if (string.IsNullOrEmpty(value) || key == value) return;

            string normalized = NormalizeLineEndings(value);
            if (normalizeNumbers)
                normalized = ExtractNumbersToPlaceholders(normalized, out _);

            Of(ownUi).Target.TryAdd(normalized.TrimEnd(), 0);
            if (!ownUi) _sourceOfTarget[normalized.TrimEnd()] = key;
            IndexReadback(key, value, ownUi);
            IndexLines(key, value, ownUi);
        }

        // The game's translations, by value (the exact index's key shape) → the source line they
        // translate. What a translation BRINGS is its letters its own source did not have: the font
        // notice judges only those (FontCoverage.Record).
        private readonly ConcurrentDictionary<string, string> _sourceOfTarget = new ConcurrentDictionary<string, string>();

        /// <summary>
        /// The source line a translation of the game was made from, or null when this text is not
        /// one (or not in the shape the exact index holds).
        /// </summary>
        public string SourceOf(string text, bool normalizeNumbers)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string normalized = NormalizeLineEndings(text);
            if (normalizeNumbers) normalized = ExtractNumbersToPlaceholders(normalized, out _);
            return _sourceOfTarget.TryGetValue(normalized.TrimEnd(), out var key) ? key : null;
        }

        /// <summary>The lines of a translated value of several lines — see <see cref="IsLineOfOurs"/>.</summary>
        private void IndexLines(string key, string value, bool ownUi)
        {
            if (value.IndexOf('\n') < 0) return;
            var keyLines = new HashSet<string>(StringComparer.Ordinal);
            foreach (string k in key.Split('\n'))
            {
                string nk = LineKey(k);
                if (nk != null) keyLines.Add(nk);
            }
            foreach (string line in value.Split('\n'))
            {
                string n = LineKey(line);
                // A line the translation kept as it was in the source is not ours to claim.
                if (n != null && !keyLines.Contains(n)) Of(ownUi).Lines.TryAdd(n, 0);
            }
        }

        /// <summary>
        /// One line in the form its readings compare in: markup out, numbers and our slots one
        /// token, spaces collapsed. No minimum length, unlike the readback form: a short stat line
        /// ("Poids 1") is a line like any other here, and this index is asked about lines alone.
        /// </summary>
        [ThreadStatic] private static System.Text.StringBuilder _keyBuilder;

        internal static string LineKey(string line)
        {
            if (line == null) return null;
            // A scan, replacing four regular expressions that ran for every line indexed and every line read back. The results are the
            // same, held by ReadbackIndexChecks against the expressions themselves; the classes are the socle's (`KeyChars`: a digit of
            // any script, white space as Unicode has it), so a game's runtime no longer decides what a digit or a blank is.
            // 1. markup out: `<` then a letter or `/`, up to 63 more characters that are no `<` nor `>`, then `>` — only when the line has one
            string text = line.IndexOf('<') < 0 ? line : WithoutTags(line);
            // 2, 3 and 4 in one pass: a number, or one of our slots, with its sign and % is one token `#` (a slot and the number the game put
            // back in it are one; the slot may or may not have swallowed them: "[!v*0]" held "-20%"); tokens side by side and any `#` run are
            // one; any run of blanks is one space
            var s = _keyBuilder ?? (_keyBuilder = new System.Text.StringBuilder(256));
            s.Length = 0;
            bool lastHash = false, lastSpace = false;
            for (int i = 0; i < text.Length;)
            {
                char first = text[i];
                // only a sign, a slot's bracket or a digit can begin a token: the rest of the line is not asked
                int end = first == '-' || first == '+' || first == '[' || first == '−' || KeyChars.IsDigit(first) ? TokenEnd(text, i) : i;
                char c = end > i ? '#' : first;
                i = end > i ? end : i + 1;
                if (c == '#') { if (!lastHash) s.Append('#'); lastHash = true; lastSpace = false; }
                else if (KeyChars.IsSpace(c)) { if (!lastSpace) s.Append(' '); lastSpace = true; lastHash = false; }
                else { s.Append(c); lastHash = false; lastSpace = false; }
            }
            string key = s.ToString().Trim();
            return key.Length == 0 ? null : key;
        }

        private static string WithoutTags(string line)
        {
            var s = new System.Text.StringBuilder(line.Length);
            for (int i = 0; i < line.Length;)
            {
                if (line[i] == '<' && i + 1 < line.Length && (line[i + 1] == '/' || (line[i + 1] >= 'A' && line[i + 1] <= 'Z') || (line[i + 1] >= 'a' && line[i + 1] <= 'z')))
                {
                    int k = i + 2, run = 0;
                    while (k < line.Length && run < 63 && line[k] != '<' && line[k] != '>') { k++; run++; }
                    if (k < line.Length && line[k] == '>') { i = k + 1; continue; }
                }
                s.Append(line[i]); i++;
            }
            return s.ToString();
        }

        // `[-+−]?( [!letters*digits] | digits([.,]digits)* )%?` at `at`: where it ends, or `at` when nothing matches there.
        private static int TokenEnd(string s, int at)
        {
            if (at < s.Length && (s[at] == '-' || s[at] == '+' || s[at] == '−'))
            {
                int signed = BodyEnd(s, at + 1);
                return signed >= 0 ? PercentEnd(s, signed) : at;   // a sign no number follows is no token: the regex tried without it, and a sign is no body
            }
            int body = BodyEnd(s, at);
            return body >= 0 ? PercentEnd(s, body) : at;
        }

        private static int PercentEnd(string s, int end) => end < s.Length && s[end] == '%' ? end + 1 : end;

        private static int BodyEnd(string s, int p)
        {
            if (p >= s.Length) return -1;
            if (s[p] == '[')
            {
                int k = p + 1;
                if (k < s.Length && s[k] == '!')
                {
                    k++;
                    int letters = k;
                    while (k < s.Length && ((s[k] >= 'A' && s[k] <= 'Z') || (s[k] >= 'a' && s[k] <= 'z'))) k++;
                    if (k > letters && k < s.Length && s[k] == '*')
                    {
                        k++;
                        int digits = k;
                        while (k < s.Length && KeyChars.IsDigit(s[k])) k++;
                        if (k > digits && k < s.Length && s[k] == ']') return k + 1;
                    }
                }
                return -1;
            }
            if (!KeyChars.IsDigit(s[p])) return -1;
            int e = p;
            while (e < s.Length && KeyChars.IsDigit(s[e])) e++;
            // ([.,]digits+)* — a point or comma not followed by a digit is not taken
            while (e + 1 < s.Length && (s[e] == '.' || s[e] == ',') && KeyChars.IsDigit(s[e + 1]))
            {
                e++;
                while (e < s.Length && KeyChars.IsDigit(s[e])) e++;
            }
            return e;
        }

        /// <summary>
        /// Is this one line one of the lines of a translation of ours? For a text the game composed
        /// from lines it read back (TextRouter.Lines) — ours kept, its own translated. Not a gate
        /// question: see <see cref="Side.Lines"/>.
        /// </summary>
        public bool IsLineOfOurs(string line, bool ownUi)
        {
            string n = LineKey(line);
            return n != null && Of(ownUi).Lines.ContainsKey(n);
        }

        /// <summary>
        /// Mark a displayed text as one of ours WITHOUT a value to index it from: a stale
        /// translation whose entry is gone from the reloaded cache is kept on screen and must never
        /// be queued. Takes the key shape, trailing whitespace trimmed, as the exact index holds it.
        /// </summary>
        public void MarkTarget(string trimmedNormalized, bool ownUi)
        {
            if (string.IsNullOrEmpty(trimmedNormalized)) return;
            Of(ownUi).Target.TryAdd(trimmedNormalized, 0);
        }

        /// <summary>
        /// The exact half alone: is this key-shaped text one of the values we wrote? Asked by the
        /// scanner to decide whether a component already shows translated text (and so wants the
        /// clone font), where the decoration-insensitive half would say more than it knows.
        /// </summary>
        public bool IsTarget(string trimmedNormalized, bool ownUi)
        {
            if (string.IsNullOrEmpty(trimmedNormalized)) return false;
            return Of(ownUi).Target.ContainsKey(trimmedNormalized);
        }

        /// <summary>
        /// "This text is ALREADY in the target language — do not translate it." The single question
        /// every gate must ask, and the single place that answers it: the exact reverse cache, then
        /// the decoration-insensitive index.
        /// </summary>
        /// <param name="text">The text as shown.</param>
        /// <param name="normalizedTrimmed">The same text in the key shape, trailing whitespace trimmed — what the exact index holds. The caller computes it; this class never touches the game's variables.</param>
        /// <param name="ownUi">
        /// Which side is asking. 🔴 **The two never answer for each other**: a mod-interface
        /// translation that marked a GAME text as already translated would take that line out of
        /// what gets published, invisibly.
        /// </param>
        public bool IsAlreadyTarget(string text, string normalizedTrimmed, bool ownUi)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (normalizedTrimmed != null && Of(ownUi).Target.ContainsKey(normalizedTrimmed)) return true;
            return IsReadback(text, ownUi);
        }

        /// <summary>
        /// True when the text is one of our own translations handed back by the game with a different
        /// decoration — or a fragment of a presented string of ours. Callers must treat it exactly
        /// like an exact reverse-cache hit: leave the text alone. Nothing on screen changes — the
        /// game's own rendering is kept as the developer built it; we simply refuse to learn from it.
        /// </summary>
        public bool IsReadback(string text, bool ownUi)
        {
            if (string.IsNullOrEmpty(text)) return false;
            // A short presented form of ours, as written (_presentedExact): the game's side only,
            // like every presented form.
            if (!ownUi && _presentedExact.ContainsKey(text)) return true;
            var index = Of(ownUi).Readback;
            if (index.Count == 0) return IsFragmentOfPresentedText(text);
            string n = NormalizeForReadbackMatch(text);
            if (n == null || !index.ContainsKey(n)) return IsFragmentOfPresentedText(text);

            bool first;
            lock (_skipLogged) first = Debug != null && _skipLogged.Add(text);
            if (first)
            {
                Debug($"[Readback] Not queued, this is our own translation re-decorated by the game: '{(text.Length > 60 ? text.Substring(0, 60) + "..." : text)}'");
            }
            return true;
        }
    }
}
