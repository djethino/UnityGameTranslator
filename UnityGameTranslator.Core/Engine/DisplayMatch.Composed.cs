using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core
{
    public sealed partial class DisplayMatch
    {
        // === Rung "composed" ================================================================================
        //
        // A line the game ASSEMBLES from several texts the file holds: a tooltip or a name glued from pieces,
        // `+5⏎3⏎Cost: 2`. Cut into known pieces with glue between them — glue: neither letter, mark nor digit
        // (Unicode categories, UnicodeInfo), a number slot or a tag — and never inside a word (UAX #14,
        // LineBreaker): the translations are joined with the SHOWN glue, each piece's number slots renumbered to
        // the line's.
        //
        // Two pieces touching with no glue (`AB` where `A` and `B` are entries) are NOT joined: the order of
        // words may change from one language to another, and which piece comes first in the target is not known.
        // That case is for the model, with the pieces as a glossary.
        //
        // 🔴 **Not a rung that decides** (see DisplayMatch): it answers only when EVERY piece is known. The words a
        // text holds that no entry knows are not answered here (the `Keeping` rung, once the router has decided the
        // text is the game's, settled, and would be sent).
        //
        // ⚠ **Left to its own tranche, said here so nothing is silently missing**: a key with several holes
        // (`[!v*0] learned [!v*1]`) as a piece of a line, a piece with ONE number slot filled by a known word, a piece
        // holding tags of its own inside (shown with the line's tags), and the date words (AM / PM) the game's runtime
        // writes — the last asks the runtime's culture, which the mod does not (analyse/pieges-projet.md).

        private const char Slot = (char)0xE000;                    // a number slot [!v*N], whatever its N
        private const char TagGlue = (char)0xE001;                 // a tag, or a variable's slot: glue the line keeps
        private const string VariablePrefix = "[!STR*";        // VariableManager.Prefix — that file is Unity-side, this one is pure

        private static readonly Regex Number = new Regex(@"\[!v\*([0-9]+)\]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex NumberSlotAtEnd = new Regex(@"\[!v\*[0-9]+\]$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex VariableSlotAtEnd = new Regex(@"\[!STR\*[0-9]+\]$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex Wrapped = new Regex(@"^(?:<[^<>]+>)+([^<>]*?)(?:<[^<>]+>)+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex AnyTag = new Regex(@"<[^<>]*>", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex OpeningTags = new Regex(@"^((?:</[^<>]*>)*)(.*)$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        private static readonly char[] TagBreakers = { '<', '\n' };

        // A letter stands for a variable's slot when the glue between two pieces is judged, as a digit stands for a number slot.
        private const char ShownWord = 'A';

        // The pieces: the line's flat text of an entry → its key, by the length of that flat text. Entered by key,
        // and re-entered when the key's line changes (its translation decides whether it is a piece at all).
        private readonly Dictionary<int, Dictionary<string, string>> _pieces = new Dictionary<int, Dictionary<string, string>>();
        private readonly HashSet<string> _wrapped = new HashSet<string>(StringComparer.Ordinal);                              // keys whose piece is their inside
        private int[] _pieceLengths = new int[0];
        private bool _pieceLengthsStale;

        // Whether the target language spaces what the source glues, measured on the file — kept as a sum over the keys.
        // One byte a key: the four counts it adds are each 0 or 1.
        private readonly Dictionary<string, byte> _spacingOf = new Dictionary<string, byte>(StringComparer.Ordinal);
        private const byte ToTargetBit = 1, ToSourceBit = 2, KeySpacedBit = 4, ValueSpacedBit = 8;
        private int _toTarget, _toSource, _keysSpaced, _valuesSpaced;

        // Cuts already made: the same tooltip is rewritten every frame. Forgotten with every change of the file.
        private readonly ShapedMemo<(string Value, int Count)> _composedMemo = new ShapedMemo<(string Value, int Count)>();
        // ⚠ **What grows here, and what bounds it.** One entry per DISTINCT line of the texts asked, numbers included: a
        // line of a several-line text that holds a number the game changes (« HP: 12 », a clock) is a new line at each
        // value, and is kept under its own text. Bounded by the SCENE (TextRouter.Clear) and by the file changing — not
        // before. Decided (lead, 2026-11-14): kept so, rather than put under its shape like a whole text's (_composedByShape),
        // because a log of a hundred lines whose numbers differ would then be cut again line by line at every write. The
        // order of magnitude accepted: a clock a second for an hour in one scene is a few thousand short entries, well under
        // a megabyte. NOT measured in a game on a long scene: no ceiling in number, by decision.
        private readonly Dictionary<string, (string Value, int Count, List<string> Kept)> _lineMemo = new Dictionary<string, (string Value, int Count, List<string> Kept)>(StringComparer.Ordinal);

        // Where a piece holding a line break may cross from one line of a text into the next (see CrossReason).
        private Dictionary<string, HashSet<string>> _crossEnds;
        private int[] _crossEndLengths;
        private List<(string Holds, string Next)> _crossHolds;
        private HashSet<string> _crossNext;
        private int[] _crossNextLengths;
        private bool _anyMayCross;
        private bool _crossStale = true;

        private void ClearComposed()
        {
            _pieces.Clear(); _wrapped.Clear();
            _pieceLengths = new int[0]; _pieceLengthsStale = false;
            _spacingOf.Clear(); _toTarget = _toSource = _keysSpaced = _valuesSpaced = 0;
            ForgetCuts();
            _crossStale = true;
        }

        private void ForgetCuts() { _composedMemo.Clear(); _keepingMemo.Clear(); _lineMemo.Clear(); ForgetRedress(); }

        /// <summary>How many cuts are kept (texts and lines), for the replay's report on a long session.</summary>
        internal int CutsKept { get { lock (_gate) { return _composedMemo.Count + _keepingMemo.Count + _lineMemo.Count + RedressKept; } } }

        /// <summary>
        /// Forget every kept cut. Said when the texts of a moment are over — a scene change, as every other table of the router
        /// keyed by text goes (TextRouter.Clear). The file changing says it by itself.
        /// </summary>
        internal void SceneChanged() { lock (_gate) { ForgetCuts(); } FoldTemplates(); }

        /// <summary>
        /// A text the reveal of a component has moved past: the next frame is longer, and this one will not be asked again.
        /// Kept, each frame of a page typed letter by letter would stay for good — a table that grows with the square of the
        /// page. Its cut goes, and the cut of its LAST line (the only one the next frame changes; the finished lines stay,
        /// the same as before). Said by the router, which is the one that sees the reveal move on.
        /// </summary>
        internal void ForgetCut(string normalizedText)
        {
            if (string.IsNullOrEmpty(normalizedText)) return;
            string bare = WithoutControls(normalizedText, out _);
            lock (_gate)
            {
                _composedMemo.Remove(bare);
                _keepingMemo.Remove(bare);
                ForgetRedressOf(bare);
                string last = bare.Substring(bare.LastIndexOf((char)10) + 1);
                _lineMemo.Remove("0" + last);
                _lineMemo.Remove("1" + last);
            }
        }

        /// <summary>Bench only (see EnterComposed): null means every usable entry may be a piece. Set before the file is entered.</summary>
        internal Func<string, TranslationEntry, bool> PieceRule;

        private void EnterComposed(string key, List<string> tags)
        {
            ForgetCuts();
            _crossStale = true;
            // a file entered whole: every index was cleared, so no key is held yet and there is nothing to leave
            if (_sortedKeysInOrder) { LeavePiece(key); LeaveSpacing(key); }
            if (!_store.TryGetValue(key, out var entry) || !Usable(entry)) return;

            // The language's spacing, measured on what the file holds: lines where ONE side holds a space and the other none.
            {
                bool inKey = key.IndexOf(' ') >= 0, inValue = entry.ShownOrValue.IndexOf(' ') >= 0;
                int a = !inKey && inValue ? 1 : 0, b = inKey && !inValue ? 1 : 0;
                int ks = SpacesWords(key) ? 1 : 0, vs = SpacesWords(entry.ShownOrValue) ? 1 : 0;
                // A line that says nothing about the language adds nothing and is not kept (most lines of a file).
                byte bits = (byte)(a * ToTargetBit | b * ToSourceBit | ks * KeySpacedBit | vs * ValueSpacedBit);
                if (bits != 0) _spacingOf[key] = bits;
                _toTarget += a; _toSource += b; _keysSpaced += ks; _valuesSpaced += vs;
            }

            // BENCH SWITCH, off (null) in the game: which entries may be a piece of another line. The replay sets it to measure a rule
            // (analyse/smart-suivi-mod.md, "Les morceaux d'une ligne composée"); nothing in the Core sets it.
            if (PieceRule != null && !PieceRule(key, entry)) return;

            // A piece is an entry with a letter and no tag of its own (its tags are the line's glue) — or the inside of an
            // entry wrapped whole in tags, its translation wrapped the same way: `<size=[!v*0]>道路 [!v*1]级</size>` gives
            // `道路 [!v*1]级`, which a building's tooltip shows inside its own tags.
            bool tagged = tags != null && tags.Count > 0;
            string pieceText = !tagged ? key : Inside(key);
            if (pieceText == null) return;   // an entry holding tags of its own inside: its tranche
            string value = entry.ShownOrValue;
            if (tagged && Inside(value) == null) return;
            string flat = Flatten(pieceText);
            if (!HasContent(flat)) return;

            // A piece carrying the game's glue at an edge keeps it only when its translation keeps glue there too:
            // `武器/` « Armes » lost the slash, `解锁需要:` « Déverrouillage requis : » kept its colon — the first is no piece.
            bool EdgeGlue(string f, int at) => f[at] != Slot && !IsContent(f, at);
            string flatValue = Flatten(tagged ? Inside(value) ?? value : value);
            if (flatValue.Length == 0
                || EdgeGlue(flat, 0) && !EdgeGlue(flatValue, 0)
                || EdgeGlue(flat, flat.Length - 1) && !EdgeGlue(flatValue, flatValue.Length - 1)) return;

            if (!_pieces.TryGetValue(flat.Length, out var byText)) { _pieces[flat.Length] = byText = new Dictionary<string, string>(StringComparer.Ordinal); _pieceLengthsStale = true; }
            if (byText.ContainsKey(flat)) return;   // the first entry holding these words keeps them
            byText[flat] = key;
            if (tagged) _wrapped.Add(key);
        }

        private void LeavePiece(string key)
        {
            // The flat text a key would be entered under comes from the key alone, so it is not kept beside it.
            _wrapped.Remove(key);
            string pieceText = key.IndexOf('<') >= 0 && Markup.Extract(key, out var tags) != null && tags.Count > 0 ? Inside(key) : key;
            if (pieceText == null) return;
            string flat = Flatten(pieceText);
            if (_pieces.TryGetValue(flat.Length, out var byText) && byText.TryGetValue(flat, out var holder) && holder == key)
            {
                byText.Remove(flat);
                if (byText.Count == 0) { _pieces.Remove(flat.Length); _pieceLengthsStale = true; }
            }
        }

        private void LeaveSpacing(string key)
        {
            if (!_spacingOf.TryGetValue(key, out var was)) return;
            _spacingOf.Remove(key);
            _toTarget -= was & ToTargetBit; _toSource -= (was & ToSourceBit) >> 1; _keysSpaced -= (was & KeySpacedBit) >> 2; _valuesSpaced -= (was & ValueSpacedBit) >> 3;
        }

        private int[] PieceLengths()
        {
            if (_pieceLengthsStale)
            {
                _pieceLengths = _pieces.Keys.OrderBy(l => l).ToArray();
                _pieceLengthsStale = false;
            }
            return _pieceLengths;
        }

        /// <summary>The inside of a text wrapped whole in tags, with no tag in it; null otherwise.</summary>
        internal static string Inside(string text)
        {
            // `^(?:<[^<>]+>)+([^<>]*?)(?:<[^<>]+>)+$`, by a scan: a run of tags, text with no `<` nor `>`, a run of tags, the end
            if (string.IsNullOrEmpty(text) || text[0] != '<') return null;
            int i = TagRunEnd(text, 0);
            if (i == 0) return null;
            int inner = i;
            while (i < text.Length && text[i] != '<' && text[i] != '>') i++;
            if (i == inner || i >= text.Length || text[i] != '<') return null;
            // `$` is the end of the text, or just before its final line break
            int end = TagRunEnd(text, i);
            return end > i && (end == text.Length || (end == text.Length - 1 && text[end] == '\n')) ? text.Substring(inner, i - inner) : null;
        }

        /// <summary>The end of the run of tags (`&lt;`, at least one character, no `&lt;` or `&gt;`, `&gt;`) from <paramref name="at"/>; <paramref name="at"/> when none.</summary>
        private static int TagRunEnd(string text, int at)
        {
            int p = at;
            while (p < text.Length && text[p] == '<')
            {
                int close = p + 1;
                while (close < text.Length && text[close] != '<' && text[close] != '>') close++;
                if (close == p + 1 || close >= text.Length || text[close] != '>') break;
                p = close + 1;
            }
            return p;
        }

        /// <summary>A piece's text and translation: the entry's own, or the inside of both when it is wrapped.</summary>
        private (string Key, string Value) PieceOf(string key)
            => _wrapped.Contains(key) ? (Inside(key), Inside(_store[key].ShownOrValue)) : (key, _store[key].ShownOrValue);

        /// <summary>Whether the target language spaces what the source glues (+1), the reverse (-1), or neither (0) — measured on the file.</summary>
        private int Spacing()
        {
            // The file says it: among its lines where ONE side holds a space and the other none, which side has it. And
            // one side spaces FAR less than the other (a language that glues its words): English to French has more
            // entries spaced by their translation than the reverse, yet English spaces its words as much (a letter glued
            // to a number is then the source's own). Nothing of a script is written here.
            //
            // 🔴 **It DECIDES only on evidence, and abstains (0 = leave the glue as the game wrote it) otherwise.** A file
            // of three lines is not a language: a majority counts when it exceeds what chance would give by two standard
            // deviations of a fair coin (a margin of 2·√n over the n lines that say anything). 1 against 0, 4 against 0,
            // 3 against 2 abstain; 9 against 0 decides.
            //
            // ⚠ **Where the « two » comes from: a CHOICE, not a measure.** It is the usual confidence of a sign test (about
            // 95 %), taken by the author of this port. The prototype never measured it: it only compared the two counts
            // (`toTarget > toSource`) and the ratio of spaced keys to spaced values. What would change it: counting, on the
            // cold files of the games at hand, the smallest number of lines at which the decision taken on that many lines
            // is already the decision taken on the whole file — if that number is far above or below what 2·√n gives, the
            // factor follows the measure. Until then it only decides where a coin would also have decided.
            if (Decisive(_toTarget, _toSource) && _keysSpaced * 2 < _valuesSpaced) return 1;
            if (Decisive(_toSource, _toTarget) && _valuesSpaced * 2 < _keysSpaced) return -1;
            return 0;
        }

        private static bool Decisive(int majority, int minority)
            => majority > minority && majority - minority > 2 * Math.Sqrt(majority + minority);

        private static bool SpacesWords(string s)
        {
            for (int i = 1; i + 1 < s.Length; i++)
                if (s[i] == ' ' && TextNormalization.IsWordCharacter(s[i - 1]) && TextNormalization.IsWordCharacter(s[i + 1])) return true;
            return false;
        }

        /// <summary>
        /// Rung "composed": the line cut into known pieces with glue between each, their translations joined with the
        /// shown glue; null when it cannot be cut so, or when two pieces touch with no glue.
        /// </summary>
        public string Composed(string normalizedText, out int pieceCount)
        {
            pieceCount = 0;
            if (string.IsNullOrEmpty(normalizedText)) return null;
            lock (_gate)
            {
                if (_composedMemo.TryGet(normalizedText, out var known)) { pieceCount = known.Count; return known.Value; }
                string value = Compose(normalizedText, false, out pieceCount, out _);
                _composedMemo.Set(normalizedText, (value, pieceCount));
                return value;
            }
        }

        /// <summary>
        /// Two texts joined as shown: a space where the shown characters each side are a word or a number and the
        /// language spaces what the source glues. The same rule as between two pieces.
        /// </summary>
        public string JoinShown(string left, string right)
        {
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return left + right;
            lock (_gate)
            {
                if (Spacing() <= 0) return left + right;
                if (LastShown(left) is char l && FirstShown(right) is char f && NeedsSpace(l, f)) return left + " " + right;
                return left + right;
            }
        }

        private static bool WordOrDigit(char c)
            => TextNormalization.IsWordCategory(UnicodeInfo.CategoryOf(c)) || UnicodeInfo.CategoryOf(c) == UnicodeCategory.DecimalDigitNumber;
        private static bool IsDigit(char c) => UnicodeInfo.CategoryOf(c) == UnicodeCategory.DecimalDigitNumber;
        private static bool NeedsSpace(char left, char right) => WordOrDigit(left) && WordOrDigit(right) && !(IsDigit(left) && IsDigit(right));

        // ── the cut ────────────────────────────────────────────────────────────────────────────────────

        /// <param name="asLine">The text is a line of a larger one (ComposeByLines): a line that is one entry whole is a
        /// piece of it, not a text the ladder answers.</param>
        // BENCH SWITCH, null in the game (analyse/smart-suivi-mod.md, "Les morceaux d'une ligne composée"): which lines may be ONE
        // PIECE AMONG OTHERS. A line that is alone in its text (dressed in tags, glue around it) is always answered; beside another
        // piece or a word kept as shown it is a piece only when the rule says so. Nothing in the Core sets it.
        internal Func<string, TranslationEntry, bool> AloneRule;
        /// <summary>With <see cref="AloneRule"/>: the rule binds only a text that may keep words as shown (nothing translates), never the ladder's composition.</summary>
        internal bool AloneRuleOnlyKeeping;
        private Func<string, bool> _pieceFilter;   // the restricted pass of Compose: only the pieces the rule allows
        private readonly List<string> _usedPieces = new List<string>();

        private bool PieceAllowed(string key) => _store.TryGetValue(key, out var entry) && AloneRule(key, entry);

        private string Compose(string normalizedText, bool unknownWords, out int pieceCount, out List<string> kept, bool asLine = false)
        {
            if (AloneRule == null || (AloneRuleOnlyKeeping && !unknownWords)) return ComposeCore(normalizedText, unknownWords, out pieceCount, out kept, asLine);
            _pieceFilter = null; _usedPieces.Clear();
            string whole = ComposeCore(normalizedText, unknownWords, out pieceCount, out kept, asLine);
            // a text of several lines is decided line by line, each by its own call
            if (whole == null || (normalizedText.IndexOf((char)10) >= 0 && !APieceMayCrossALine(normalizedText))) return whole;
            if (pieceCount + kept.Count <= 1 || _usedPieces.TrueForAll(PieceAllowed)) return whole;
            _pieceFilter = PieceAllowed;
            try { return ComposeCore(normalizedText, unknownWords, out pieceCount, out kept, asLine); }
            finally { _pieceFilter = null; }
        }

        private string ComposeCore(string normalizedText, bool unknownWords, out int pieceCount, out List<string> kept, bool asLine = false)
        {
            pieceCount = 0;
            kept = new List<string>();
            // ⚠ **An optimisation, not a rule**: where no piece may cross a line break, cutting line by line gives the very
            // answer cutting the whole text would, only faster and kept per line. No case can tell the two apart; what holds
            // it is the measure (DisplayMatchChecks.WhatItCosts: a text of 20 000 characters, a few ms, linear).
            if (normalizedText.IndexOf('\n') >= 0 && !APieceMayCrossALine(normalizedText))
                return ComposeByLines(normalizedText, unknownWords, out pieceCount, out kept);
            string flat = Flatten(normalizedText, out var map);
            int n = flat.Length;
            if (n == 0) return null;
            var edge = new bool[n + 1];
            edge[0] = edge[n] = true;
            var opportunity = new bool[n + 1];
            foreach (var o in LineBreaker.Opportunities(flat)) { edge[o.Key] = true; opportunity[o.Key] = true; }
            // ONE sign between two letters with no line-break opportunity on either side is inside the word: `I'm`, `l'étais`
            // (UAX #14 breaks around neither apostrophe). As glue, the cut took `I` for a word of the file. A slash or a
            // hyphen allows a break after it: still glue. Never a sign that opens or closes (Unicode Ps / Pe): UAX #14 breaks
            // around `[` in `Bob[Thought]` no more than around an apostrophe.
            var inWord = new bool[n];
            for (int q = 1; q + 1 < n; q++)
                if (!IsContent(flat, q) && flat[q] != Slot && IsContent(flat, q - 1) && IsContent(flat, q + 1) && !opportunity[q] && !opportunity[q + 1]
                    && UnicodeInfo.CategoryOf(flat[q]) != UnicodeCategory.OpenPunctuation && UnicodeInfo.CategoryOf(flat[q]) != UnicodeCategory.ClosePunctuation
                    && HasLetter(flat.Substring(q - 1, 1)) && HasLetter(flat.Substring(q + 1, 1)))
                    inWord[q] = true;
            for (int p = 1; p < n; p++) if (!Content(flat, inWord, p - 1) || !Content(flat, inWord, p)) edge[p] = true;
            return Cut(normalizedText, flat, map, edge, inWord, unknownWords, out pieceCount, out kept, asLine);
        }

        // A text of several lines no piece can cross: its cut is the cut of each line, the line break being glue — a cut
        // never spans glue but with a piece, and the cost of an unknown word outweighs every piece of its own line as of the
        // whole text. Each line is cut once and kept: a game's log rewritten whole at each line it gains — a hundred lines,
        // ten thousand characters — was cut whole at every write.
        private string ComposeByLines(string normalizedText, bool unknownWords, out int pieceCount, out List<string> kept)
        {
            pieceCount = 0;
            kept = new List<string>();
            var parts = new List<string>();
            foreach (string line in normalizedText.Split('\n'))
            {
                // a line with nothing to cut (empty, or tags alone) is glue, shown as it is
                if (!HasContent(Flatten(line))) { parts.Add(line); continue; }
                string memoKey = (unknownWords ? "1" : "0") + line;
                if (!_lineMemo.TryGetValue(memoKey, out var known))
                {
                    string value = Compose(line, unknownWords, out int count, out var lineKept, asLine: true);
                    _lineMemo[memoKey] = known = (value, count, lineKept);
                }
                if (known.Value == null) { pieceCount = 0; kept = new List<string>(); return null; }
                parts.Add(known.Value);
                pieceCount += known.Count;
                kept.AddRange(known.Kept);
            }
            return string.Join("\n", parts);
        }

        /// <summary>Content of the line as the cut reads it: a letter or a digit, or a sign inside a word (Compose).</summary>
        private static bool Content(string flat, bool[] inWord, int p) => IsContent(flat, p) || inWord[p];

        private void EnsureCross()
        {
            if (!_crossStale) return;
            var crossEnds = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // the line's end → what the next opens with
            var crossHolds = new List<(string Holds, string Next)>();
            var crossNext = new HashSet<string>(StringComparer.Ordinal);                       // a one-slot piece's slot alone on its first line
            bool anyMayCross = false;
            void Ends(string end, string next)
            {
                if (!crossEnds.TryGetValue(end, out var nexts)) crossEnds[end] = nexts = new HashSet<string>(StringComparer.Ordinal);
                nexts.Add(next);
            }
            foreach (var byLength in _pieces.Values)
                foreach (string f in byLength.Keys)
                {
                    int br = f.IndexOf('\n');
                    if (br < 0) continue;
                    string seg = f.Substring(0, br);
                    // the piece's second line up to its first slot: what the next line of the text must open with
                    int nextBreak = f.IndexOf('\n', br + 1);
                    string next = nextBreak < 0 ? f.Substring(br + 1) : f.Substring(br + 1, nextBreak - br - 1);
                    int nextSlot = next.IndexOf(Slot);
                    if (nextSlot >= 0) next = next.Substring(0, nextSlot);
                    Ends(seg, next);
                    int slotAt = f.IndexOf(Slot);
                    if (slotAt < 0 || slotAt >= br || f.IndexOf(Slot, slotAt + 1) >= 0) continue;
                    string tail = seg.Substring(slotAt + 1), head = seg.Substring(0, slotAt);
                    if (tail.Length > 0) Ends(tail, next);
                    else if (head.Length > 0) crossHolds.Add((head, next));
                    else if (next.Length > 0) crossNext.Add(next);
                    else anyMayCross = true;
                }
            _crossEnds = crossEnds; _crossEndLengths = crossEnds.Keys.Select(h => h.Length).Distinct().OrderBy(l => l).ToArray();
            _crossHolds = crossHolds; _anyMayCross = anyMayCross;
            _crossNext = crossNext; _crossNextLengths = crossNext.Select(h => h.Length).Distinct().OrderBy(l => l).ToArray();
            _crossStale = false;
        }

        private bool APieceMayCrossALine(string text) => CrossReason(text) != null;

        /// <summary>Why a text of several lines is cut whole; null when it is cut line by line.</summary>
        private string CrossReason(string text)
        {
            EnsureCross();
            if (_anyMayCross) return "a one-slot piece is its slot alone, then a line break";
            var lines = text.Split('\n');
            bool Opens(string nextFlat, string start) => start.Length == 0 || nextFlat.StartsWith(start, StringComparison.Ordinal);
            for (int l = 0; l + 1 < lines.Length; l++)
            {
                string flat = Flatten(lines[l]), nextFlat = Flatten(lines[l + 1]);
                foreach (int len in _crossEndLengths)
                {
                    if (len > flat.Length) break;
                    if (_crossEnds.TryGetValue(flat.Substring(flat.Length - len), out var nexts) && nexts.Any(x => Opens(nextFlat, x)))
                        return $"line {l} ends as a piece's first line does, and the next opens as its second";
                }
                foreach (var (holds, next) in _crossHolds)
                    if (flat.IndexOf(holds, StringComparison.Ordinal) >= 0 && Opens(nextFlat, next)) return $"line {l} holds a one-slot piece's start";
                foreach (int len in _crossNextLengths)
                {
                    if (len > nextFlat.Length) break;
                    if (_crossNext.Contains(nextFlat.Substring(0, len))) return $"line {l + 1} opens as a one-slot piece's second line";
                }
            }
            return null;
        }

        /// <summary>
        /// The line cut into known pieces with glue between them; with <paramref name="unknownWords"/>, a whole word no
        /// entry knows may stand as it is shown, at a cost above any number of pieces — the cut that leaves the fewest
        /// unknown words wins, and a known piece is never set aside. Null when no cut covers it.
        /// </summary>
        private string Cut(string normalizedText, string flat, int[] map, bool[] edge, bool[] inWord, bool unknownWords, out int pieceCount, out List<string> kept, bool asLine = false)
        {
            pieceCount = 0;
            kept = new List<string>();
            bool IsWord(int p) => Content(flat, inWord, p);
            int n = flat.Length;
            int unknownCost = n + 1;
            var unknown = new bool[n + 1];   // the span ending here is a word kept as shown
            bool Glue(int p) => !IsWord(p);
            var best = new int[n + 1];
            var from = new int[n + 1];
            var piece = new string[n + 1];
            var filledAt = new string[n + 1];   // a template's translation, filled, for the span ending here
            var filledKept = new List<string>[n + 1];
            for (int i = 1; i <= n; i++) best[i] = int.MaxValue;
            var lengths = PieceLengths();
            // the templates (a key with holes: `[!v*0] won [!v*1]`) whose anchor the text holds — a piece too, inside a line
            var templates = TemplatePieces(normalizedText);
            var lineTemplates = templates == null ? null : new Dictionary<int, List<Template>>();
            var anchorsIn = templates == null ? null : new Dictionary<Template, List<int>>();
            // How long a span a template may fill: the key's own fixed text plus, for each hole, the longest thing a hole of the token
            // rung can hold — an entry the file knows (the longest piece), a word of this line, a run of signs of this line (what the game
            // shows in place of a number), and the two glue characters of the tags wrapping a value. A span longer than that cannot match,
            // so it is not tried: a line of 2 000 characters held 220 000 spans for one template, 24 s.
            int maxHole = 0;
            if (templates != null)
            {
                if (lengths.Length > 0) maxHole = lengths[lengths.Length - 1];
                for (int a = 0, run = 0, signs = 0; a <= n; a++)
                {
                    run = a < n && IsWord(a) ? run + 1 : 0;
                    signs = a < n && !IsWord(a) && flat[a] != '\n' ? signs + 1 : 0;
                    if (run > maxHole) maxHole = run;
                    if (signs > maxHole) maxHole = signs;
                }
                maxHole += 2;
            }
            List<int> AnchorsIn(string text, Template t)
            {
                if (anchorsIn.TryGetValue(t, out var found)) return found;
                found = new List<int>();
                for (int at = text.IndexOf(t.Anchor, StringComparison.Ordinal); at >= 0; at = text.IndexOf(t.Anchor, at + 1, StringComparison.Ordinal)) found.Add(at);
                anchorsIn[t] = found;
                return found;
            }

            // A RUN of words joined by spaces only, kept whole, at one unknown word plus one per word: the known little words
            // of a sentence nobody knows are not translated inside it. Two unknown words around known ones cost more apart
            // than together; one unknown word beside a known one costs less apart. A language that does not space its words is
            // not touched. A run that starts at word s and ends at word w costs best[s] + unknownCost + (rank(w) - rank(s) + 1),
            // so for the end w the best start is the one with the least best[s] - rank(s): kept as a running minimum along the
            // chain of words joined by spaces, one step per word instead of one per pair of words (a text of 20 000 characters
            // took half a second). The writes keep the order they had when each start wrote its own ends: on a tie the earlier
            // writer stays.
            int chainRank = 0, chainBest = int.MaxValue, chainFrom = -1, previousEnd = -1;
            for (int i = 0; i < n; i++)
            {
                bool wordStart = unknownWords && IsWord(i) && (i == 0 || Glue(i - 1));
                int e = i;
                if (wordStart)
                {
                    while (e < n && IsWord(e)) e++;
                    int g = i;
                    while (g > 0 && flat[g - 1] == ' ') g--;
                    if (previousEnd >= 0 && g == previousEnd && g < i) chainRank++;
                    else { chainRank = 0; chainBest = int.MaxValue; chainFrom = -1; }
                    previousEnd = e;
                    if (chainFrom >= 0)
                    {
                        int through = chainBest + unknownCost + chainRank + 1;
                        if (through < best[e] || (through == best[e] && chainFrom <= from[e])) { best[e] = through; from[e] = chainFrom; piece[e] = null; unknown[e] = true; filledAt[e] = null; }
                    }
                }
                if (best[i] == int.MaxValue) continue;
                if (Glue(i) && best[i] < best[i + 1]) { best[i + 1] = best[i]; from[i + 1] = i; piece[i + 1] = null; unknown[i + 1] = false; filledAt[i + 1] = null; }
                // a whole word (a run of content between two glues) no piece covers: kept as shown
                if (wordStart)
                {
                    if (best[i] + unknownCost < best[e]) { best[e] = best[i] + unknownCost; from[e] = i; piece[e] = null; unknown[e] = true; filledAt[e] = null; }
                    if (best[i] - chainRank < chainBest) { chainBest = best[i] - chainRank; chainFrom = i; }
                }
                if (!edge[i]) continue;
                // 🔴 Two pieces NEVER touch: a piece starts at the line's start or after glue, so no cut can have a piece
                // begin where content stands on both sides. This is the one place that says it — told after the cut instead,
                // the cut chose two known pieces (cheaper than one word kept) for a word, the assembly refused them
                // touching, and the whole tooltip failed. (A second check at assembly said the same thing again; it could
                // never fire and is gone — the case `two-ideographic-pieces-touching` holds this one.)
                if (i > 0 && IsWord(i - 1) && IsWord(i)) continue;
                foreach (int len in lengths)
                {
                    if (i + len > n) break;
                    if (!edge[i + len] || best[i] + 1 >= best[i + len]) continue;
                    if (_pieces[len].TryGetValue(flat.Substring(i, len), out var key) && (_pieceFilter == null || _pieceFilter(key)))
                    { best[i + len] = best[i] + 1; from[i + len] = i; piece[i + len] = key; unknown[i + len] = false; filledAt[i + len] = null; }
                }
                // A template from here to an edge of the SAME line, its holes holding what the token rung lets them (a word it
                // kept as shown too, where nothing translates) — a piece as an entry is: it starts and ends on content, unless
                // the key itself starts (ends) with that glue. 🔴 The holes' own words are judged as the token rung judges them,
                // a WHOLE word of the span each (`Ta` + `b` of `[!v*0]b` is the start of `Tab`, never a piece).
                if (templates != null)
                {
                    int lineEnd = flat.IndexOf('\n', i);
                    if (lineEnd < 0) lineEnd = n;
                    // the templates whose anchor is in THIS line, found once per line: a game's event log holds a hundred lines
                    if (!lineTemplates.TryGetValue(lineEnd, out var inLine))
                    {
                        int lineStart = i == 0 ? 0 : flat.LastIndexOf('\n', i - 1) + 1;
                        string lineText = normalizedText.Substring(map[lineStart], map[lineEnd] - map[lineStart]);
                        List<Template> here = null;
                        foreach (var t in templates) if (lineText.IndexOf(t.Anchor, StringComparison.Ordinal) >= 0) (here ?? (here = new List<Template>())).Add(t);
                        lineTemplates[lineEnd] = inLine = here;
                    }
                    if (inLine != null)
                    {
                        // a span holds the template's anchor, whole: the first occurrence at or after the span's start puts the
                        // earliest end a span may have — read from the raw text, once per template and per start
                        int minEnd = int.MaxValue, widest = 0;
                        var from_i = new int[inLine.Count];
                        for (int k = 0; k < inLine.Count; k++)
                        {
                            from_i[k] = -1;
                            var occurrences = AnchorsIn(normalizedText, inLine[k]);
                            int at0 = occurrences.BinarySearch(map[i]);
                            if (at0 < 0) at0 = ~at0;
                            if (at0 >= occurrences.Count) continue;
                            from_i[k] = occurrences[at0] + inLine[k].Anchor.Length;   // raw end of the first anchor from here
                            if (from_i[k] < minEnd) minEnd = from_i[k];
                            widest = Math.Max(widest, inLine[k].FixedLength + inLine[k].Order.Count * maxHole);
                        }
                        // A template that opens with a text hole, then its anchor as the first fixed text: the hole of EVERY span from here is
                        // the text between here and the anchor's first occurrence (the hole takes the shortest run that lets the key match,
                        // and a hole is at least a character), whatever the span's end. When that text cannot be one a hole holds, no span
                        // of the template from here can match — said once, not once per end.
                        bool[] closed = null;
                        if (minEnd != int.MaxValue)
                            for (int k = 0; k < inLine.Count; k++)
                            {
                                var t = inLine[k];
                                if (from_i[k] < 0 || !t.OpensOnHole || t.Order[0][2] != 'T' || t.AfterFirstHole == null || t.AfterFirstHole != t.Anchor) continue;
                                int firstAnchor = from_i[k] - t.Anchor.Length;
                                // (an anchor farther than a span may reach has no span to settle: not looked at)
                                if (firstAnchor <= map[i] || firstAnchor > map[lineEnd] || firstAnchor - map[i] > t.FixedLength + t.Order.Count * maxHole) continue;
                                if (!OpenHoleMayHold(normalizedText.Substring(map[i], firstAnchor - map[i]), unknownWords)) (closed ?? (closed = new bool[inLine.Count]))[k] = true;
                            }
                        if (minEnd != int.MaxValue)
                            for (int j = i + 1; j <= lineEnd && j - i <= widest; j++)
                            {
                                if (map[j] < minEnd || !edge[j] || best[i] + 1 >= best[j]) continue;
                                bool startsOnGlue = !IsWord(i), endsOnGlue = !IsWord(j - 1);
                                string span = null;
                                for (int k = 0; k < inLine.Count; k++)
                                {
                                    var t = inLine[k];
                                    if (from_i[k] < 0 || map[j] < from_i[k] || j - i > t.FixedLength + t.Order.Count * maxHole || (closed != null && closed[k])) continue;
                                    if (startsOnGlue && !t.OpensOnGlue && !t.OpensOnHole || endsOnGlue && !t.ClosesOnGlue && !t.ClosesOnHole) continue;
                                    if (!t.OpensOnHole && flat[i] != t.FirstFlat || !t.ClosesOnHole && flat[j - 1] != t.LastFlat) continue;
                                    if (span == null) span = normalizedText.Substring(map[i], map[j] - map[i]);
                                    string filled = TemplateOnSpan(t, span, unknownWords, out var these);
                                    if (filled == null) continue;
                                    best[j] = best[i] + 1; from[j] = i; piece[j] = null; unknown[j] = false;
                                    filledAt[j] = filled; filledKept[j] = these;
                                    break;
                                }
                            }
                    }
                }
            }
            if (best[n] == int.MaxValue || best[n] == 0) return null;
            if (!asLine && best[n] == 1 && (piece[n] != null || filledAt[n] != null) && from[n] == 0) return null;   // the whole line is one entry: the ladder above had it

            // the cut, left to right
            var spans = new List<(int Start, int End, string Key, string Filled)>();
            for (int at = n; at > 0; at = from[at])
            {
                spans.Add((from[at], at, piece[at], filledAt[at]));
                if (unknown[at]) kept.Add(normalizedText.Substring(map[from[at]], map[at] - map[from[at]]));
                if (filledAt[at] != null && filledKept[at] != null) kept.AddRange(filledKept[at]);
            }
            spans.Reverse();

            var built = new StringBuilder();
            bool afterPiece = false;   // the glue being written follows a piece: the next piece makes it a JOIN (Spacing)
            bool lastWasPiece = false;
            string glue = null;
            int spacing = Spacing();

            // Each boundary of a translated piece judged on what is SHOWN: a word or a number glued to a piece where the
            // source glues them, in a language that spaces what the source glues.
            void Put(string text, bool isPiece)
            {
                if ((isPiece || lastWasPiece) && spacing > 0 && LastShown(built.ToString()) is char l && FirstShown(text) is char f && NeedsSpace(l, f))
                    built.Append(' ');
                built.Append(text);
                lastWasPiece = isPiece;
            }
            void Join(bool beforePiece)
            {
                if (glue == null) return;
                Put(afterPiece && beforePiece ? Joined(glue, spacing) : glue, false);
                glue = null;
            }

            foreach (var (start, end, key, filled) in spans)
            {
                if (key == null && filled == null) { glue = (glue ?? "") + normalizedText.Substring(map[start], map[end] - map[start]); continue; }
                if (AloneRule != null && key != null) _usedPieces.Add(key);
                pieceCount++;
                Join(true);
                afterPiece = true;
                // a template's span: its translation as filled
                if (filled != null) { Put(filled, true); continue; }
                // the piece's own slots, in the order its text holds them, become the line's slots of that span, in order
                // (a wrapped piece's inside may start at `[!v*1]`: its slots are told by their order, not their number)
                var (pieceKey, pieceValue) = PieceOf(key);
                var order = new List<int>();
                foreach (Match m in Number.Matches(pieceKey)) order.Add(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
                var lineSlots = new List<string>();
                foreach (Match m in Number.Matches(normalizedText.Substring(map[start], map[end] - map[start]))) lineSlots.Add(m.Value);
                string translation = Number.Replace(pieceValue, m =>
                {
                    int at = order.IndexOf(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
                    return at >= 0 && at < lineSlots.Count ? lineSlots[at] : m.Value;
                });
                Put(translation, true);
            }
            Join(false);
            return built.ToString();
        }

        /// <summary>The glue between two translated pieces, spaced as the target language spaces.</summary>
        private static string Joined(string glue, int spacing)
        {
            // only a glue of tags (and spaces): a visible sign between the pieces (`：`, `，`, a number) is the game's own
            // punctuation, kept as it is
            string bare = AnyTag.Replace(glue, "");
            if (bare.Trim(' ').Length > 0) return glue;
            if (spacing > 0 && bare.Length == 0)
            {
                var m = OpeningTags.Match(glue);   // closing tags stay with the piece before, the space comes after them
                return m.Groups[1].Value + " " + m.Groups[2].Value;
            }
            if (spacing < 0) return glue.Replace(" ", "");
            return glue;
        }

        // ── reading a line as the cut reads it ─────────────────────────────────────────────────────────

        /// <summary>The last character a text SHOWS: its tags skipped, a number slot (`[!v*0]`, filled after) a digit, a variable's slot a letter.</summary>
        private static char? LastShown(string s)
        {
            int i = s.Length - 1;
            while (i >= 0)
            {
                if (s[i] == '>' && s.LastIndexOf('<', i) is int open && open >= 0) { i = open - 1; continue; }
                if (s[i] == ']' && NumberSlotAtEnd.IsMatch(s.Substring(0, i + 1))) return '0';
                if (s[i] == ']' && VariableSlotAtEnd.IsMatch(s.Substring(0, i + 1))) return ShownWord;
                return s[i];
            }
            return null;
        }

        /// <summary>The first character a text SHOWS: its tags skipped, a number slot a digit, a variable's slot a letter.</summary>
        private static char? FirstShown(string s)
        {
            int i = 0;
            while (i < s.Length)
            {
                if (s[i] == '<' && s.IndexOf('>', i) is int close && close > i) { i = close + 1; continue; }
                if (string.CompareOrdinal(s, i, "[!v*", 0, 4) == 0) return '0';
                if (string.CompareOrdinal(s, i, VariablePrefix, 0, VariablePrefix.Length) == 0) return ShownWord;
                return s[i];
            }
            return null;
        }

        /// <summary>The flat text alone. A text with no tag and no slot IS its flat text: nothing is built (nearly every key).</summary>
        internal static string Flatten(string text)
            => text.IndexOf('<') < 0 && text.IndexOf('[') < 0 ? text : FlattenText(text, null);

        /// <summary>Number slots and tags each made one glue character; <paramref name="map"/>[i] is where flat character i starts in the text (and map[flat.Length] its end).</summary>
        internal static string Flatten(string text, out int[] map)
        {
            var m = new List<int>(text.Length + 1);
            string flat = FlattenText(text, m);
            m.Add(text.Length);
            map = m.ToArray();
            return flat;
        }

        /// <summary>The flat text; where each flat character starts in the text is written to <paramref name="m"/> when it is given.</summary>
        private static string FlattenText(string text, List<int> m)
        {
            var built = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                if (text[i] == '[' && i + 3 < text.Length && text[i + 1] == '!' && text[i + 2] == 'v' && text[i + 3] == '*')
                {
                    int close = text.IndexOf(']', i);
                    if (close > 0) { m?.Add(i); built.Append(Slot); i = close + 1; continue; }
                }
                // a game variable's slot ([!STR*N], the player's name) is glue like a tag: the line keeps it, the mod
                // gives its value back
                if (string.CompareOrdinal(text, i, VariablePrefix, 0, VariablePrefix.Length) == 0)
                {
                    int close = text.IndexOf(']', i);
                    if (close > 0) { m?.Add(i); built.Append(TagGlue); i = close + 1; continue; }
                }
                // a tag never spans a line nor holds another `<` (Markup.TagPattern)
                if (text[i] == '<')
                {
                    int close = text.IndexOf('>', i);
                    if (close > i + 1 && text.IndexOfAny(TagBreakers, i + 1, close - i - 1) < 0) { m?.Add(i); built.Append(TagGlue); i = close + 1; continue; }
                }
                m?.Add(i); built.Append(text[i]); i++;
            }
            return built.ToString();
        }

        internal static bool IsContent(string s, int i)
        {
            if (s[i] == Slot || s[i] == TagGlue) return false;
            var c = UnicodeInfo.CategoryOf(s, i);
            return c <= UnicodeCategory.OtherLetter || c == UnicodeCategory.NonSpacingMark || c == UnicodeCategory.SpacingCombiningMark
                || c == UnicodeCategory.EnclosingMark || c == UnicodeCategory.DecimalDigitNumber || c == UnicodeCategory.LetterNumber || c == UnicodeCategory.OtherNumber;
        }

        private static bool HasLetter(string s)
        {
            for (int i = 0; i < s.Length; i++) if (UnicodeInfo.CategoryOf(s, i) <= UnicodeCategory.OtherLetter) return true;
            return false;
        }

        private static bool HasContent(string s)
        {
            for (int i = 0; i < s.Length; i++) if (IsContent(s, i)) return true;
            return false;
        }
    }
}
