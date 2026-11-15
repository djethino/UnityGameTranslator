using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using UnityGameTranslator.Common;
using UnityGameTranslator.Core.TextShaping;

namespace UnityGameTranslator.Core
{
    public sealed partial class DisplayMatch
    {
        // === Rung "token": a key with holes the game fills ===
        //
        // `模式: {0}` is shown `模式: 剧情模式`: no key equals what is shown. A key holding a number slot (`[!v*N]`) or an open
        // text slot (`[!T*N]`) is a TEMPLATE: the fixed text of the key must be in the shown line, each hole takes what the game
        // put there, and the translation of the key is given back with each hole filled — by that text's own translation when the
        // file knows it (a name the game stores in a list: the glossary). A number slot of the key may hold a number slot of the
        // line, or a word: the same `string.Format` fills some `{0}` with a number and some with a word.
        //
        // What a hole may hold is judged (SlotsHold): a slot of the line, a text the file translates, a variable the mod declares,
        // or what stands for a number where there is none (`-`). 🔴 **And a text the file translates must be a WHOLE word of the
        // line: it never ends where a word goes on** (`Ta` + `b` of `[!v*0]b` made « 塔b » of the name of a key, `Tab`, in the
        // prototype). The cut is read from Unicode's line breaking (UAX #14), as the composition's pieces are: a script that
        // breaks between its characters (a name followed by `对`) is cut anywhere, a word of letters is not.
        //
        // The holes of a LIST (`[!L*name]`), the game's own tokens, and a word no entry knows kept as shown (nothing translates)
        // are other tranches: nothing of the format 2 is read here.
        //
        // Indexed by EVENT, never searched whole: the anchors (the longest fixed text of each key) go into one automaton made with
        // the file (<see cref="AnchorAutomaton"/>: a text is read once whatever the number of templates); a key that arrives
        // afterwards waits in a short list read beside it, until the scene changes (SceneChanged) and the automaton is made again.

        internal sealed class Template
        {
            public string Key;
            public int Sequence;                 // the order the keys were met in: of two templates as specific, the first wins
            public string Anchor;                // the longest run of fixed text outside the key's tags
            public int FixedLength;
            // What follows is worked out the first time an anchor puts the template forward (Prepare), not for every key of the
            // file at load: a file holds thousands of them and a text tries a few.
            public bool Prepared, Dead;
            public List<string> Order;           // the hole of each position, as the key writes it
            public List<string> Tags;            // the key's tags, in order: each stands for a tag of its kind in the shown line
            public TemplatePattern Pattern;
            public List<int> Touching;           // the holes of two slots touching (`{3}{0}`): the cut is searched
            public int Breaks;
            public bool MoreLines;
            /// <summary>The key itself begins (ends) with glue — a tag, a sign: only then may its span in a composed line begin (end) on glue.</summary>
            public bool OpensOnGlue, ClosesOnGlue;
            /// <summary>The key begins (ends) with a hole: its span may begin (end) on a tag when that hole's value is a text wrapped whole in tags, never on a tag it does not close.</summary>
            public bool OpensOnHole, ClosesOnHole;
            /// <summary>The first and last character of the key's fixed text as the composition reads it (tags one glue character): a span of a line is tried only where they stand.</summary>
            public char FirstFlat, LastFlat;
            /// <summary>The exact text, no tag in it, that follows the key's first hole; null when it is anything else.</summary>
            public string AfterFirstHole;
            /// <summary>One of its closed slots takes several entries glued: no length bounds its span but the line's.</summary>
            public bool Repeated;
            /// <summary>The key is closed slots and nothing else (no text, no tag): no anchor finds it, it is asked of every text that could be a run of entries.</summary>
            public bool Anchorless;
            /// <summary>The entries each hole may hold (null for a hole that is not closed).</summary>
            public ClosedSet[] ClosedSets;
            /// <summary>For each hole, the longest entry a closed slot can hold, or -1 for a hole that is not closed.</summary>
            public int[] ClosedBound;
            /// <summary>The identifier of the key (<c>TemplateIds.Of</c>): what an entry's `use` and `class` are keyed by; worked out when first asked.</summary>
            public string Id;
            /// <summary>Which of two templates a line matches is the more specific: more fixed text.</summary>
            public int Specificity => FixedLength * 2;
            /// <summary>Whether a text with this many line breaks can fill the template whole (a final break may stand outside: `$` matches before it).</summary>
            public bool LinesAllow(int textBreaks, bool endsOnBreak) => textBreaks == Breaks || (endsOnBreak && textBreaks - 1 == Breaks) || (textBreaks > Breaks && MoreLines);
        }

        private readonly Dictionary<string, Template> _templateOf = new Dictionary<string, Template>(StringComparer.Ordinal);
        private readonly List<Template> _templatesBySequence = new List<Template>();
        private AnchorAutomaton _anchors = new AnchorAutomaton();       // the templates met when the file was entered
        private int _anchored;                                           // how many templates (by sequence) the automaton holds
        private readonly List<Template> _anchorless = new List<Template>();   // the templates made of closed slots alone
        private readonly List<Template> _arrivedTemplates = new List<Template>();   // the ones that came after, read beside it
        private readonly ShapedMemo<string> _tokenMemo = new ShapedMemo<string>();
        private readonly ShapedMemo<string> _textOfMemo = new ShapedMemo<string>();
        private int _textDepth;
        private int _templateGeneration;   // moves when the templates are cleared: an automaton made meanwhile is the old file's
        // What the two ways of finding the templates of a text have COST, measured as they are used (Stopwatch ticks): the
        // automaton's pass over a text, and the look at one waiting anchor. Folding the waiting templates in is worth it only
        // when reading them costs a text more than the pass does — a number the machine and the file give, not one set by hand.
        private long _passTicks, _passTexts, _listTicks, _listAnchorsRead;
        internal int TemplateFolds;        // how many times the automaton was made again after the file was entered (for the checks)

        private static readonly char[] MarkupSigns = { '<', '>', '\n' };
        private static readonly char[] TagSigns = { '<', '>' };   // what a value standing for a number never holds

        private void ClearTemplates()
        {
            _templateOf.Clear(); _templatesBySequence.Clear(); _arrivedTemplates.Clear(); _anchorless.Clear();
            _anchors = new AnchorAutomaton(); _anchored = 0; _templateGeneration++;
            ForgetTemplates();
        }

        private void ForgetTemplates() { _tokenMemo.Clear(); _textOfMemo.Clear(); }

        private void ForgetTemplatesOf(string normalizedText) { _tokenMemo.Remove(normalizedText); _textOfMemo.Remove(normalizedText); }

        private int TemplatesKept => _tokenMemo.Count + _textOfMemo.Count;

        /// <summary>How many templates the file holds, for the checks: those in the automaton and those waiting beside it.</summary>
        internal int TemplateCount { get { lock (_gate) { return _templatesBySequence.Count; } } }
        internal int TemplatesWaiting { get { lock (_gate) { return _arrivedTemplates.Count; } } }

        private void EnterTemplate(string key)
        {
            if (_templateOf.ContainsKey(key)) return;
            var template = ScanTemplate(key);
            if (template == null) return;
            template.Sequence = _templatesBySequence.Count;
            _templateOf[key] = template;
            _templatesBySequence.Add(template);
            // no anchor to find it by: asked of every text that could be entries (AnchorlessCandidates)
            if (template.Anchorless) { _anchorless.Add(template); return; }
            // while a whole file is entered the automaton is made at the end; a key that comes later waits beside it
            if (_sortedKeysInOrder) _arrivedTemplates.Add(template);
        }

        /// <summary>The automaton of every template met so far, made again: at the end of a file entered whole, and at a scene change.</summary>
        private void BuildTemplateIndex()
        {
            var anchors = new AnchorAutomaton();
            foreach (var template in _templatesBySequence) if (!template.Anchorless) anchors.Add(template.Anchor, template.Sequence);
            anchors.Build();
            _anchors = anchors;
            _anchored = _templatesBySequence.Count;
            _arrivedTemplates.Clear();
            _passTicks = _passTexts = _listTicks = _listAnchorsRead = 0;
        }

        /// <summary>
        /// The templates that came since the file was entered, folded into the automaton: the list read beside it costs a text more
        /// with each one (about 15–20 ns an anchor, a pass of the automaton about 3 µs: 150 to 190 waiting cost a text what the
        /// automaton does). Said at the two moments the work is done — a scene change (<see cref="SceneChanged"/>) and the
        /// translation worker emptying its queue (<see cref="Settle"/>): events, never a count or a delay.
        ///
        /// The automaton is made WITHOUT the lock a text is asked under (20–40 ms at 20 000 templates: a hitch on the main thread
        /// otherwise) and put in its place under it, unless the file was entered again meanwhile; a template that arrived while it
        /// was being made stays in the list.
        /// </summary>
        private void FoldTemplates(bool onlyIfDearer = false)
        {
            List<Template> met; int generation;
            lock (_gate)
            {
                if (_arrivedTemplates.Count == 0) return;
                // asked by the worker at each emptied queue: with a model a half second a line, that is a line each time — made again
                // for ONE template the list already read in 20 ns. Done only when the waiting ones cost a text more than a pass of
                // the automaton does, by what was measured (no text read yet: nothing is lost by waiting).
                if (onlyIfDearer)
                {
                    if (_passTexts == 0 || _listAnchorsRead == 0) return;
                    double perPass = (double)_passTicks / _passTexts, perAnchor = (double)_listTicks / _listAnchorsRead;
                    if (_arrivedTemplates.Count * perAnchor <= perPass) return;
                }
                met = new List<Template>(_templatesBySequence);
                generation = _templateGeneration;
            }
            var anchors = new AnchorAutomaton();
            foreach (var template in met) if (!template.Anchorless) anchors.Add(template.Anchor, template.Sequence);
            anchors.Build();
            lock (_gate)
            {
                if (generation != _templateGeneration) return;
                _anchors = anchors;
                _anchored = met.Count;
                _arrivedTemplates.RemoveAll(t => t.Sequence < met.Count);
                TemplateFolds++;
                _passTicks = _passTexts = _listTicks = _listAnchorsRead = 0;   // the costs are those of the automaton just made
            }
        }

        /// <summary>
        /// The translation worker has emptied its queue — the work is done, a moment to look: the templates that arrived are folded
        /// into the automaton if, and only if, the list they wait in costs a text more to read than a pass of the automaton does
        /// (the costs are measured as the two are used; see <see cref="FoldTemplates"/>). Below that they wait for a scene change.
        /// </summary>
        public void Settle() => FoldTemplates(onlyIfDearer: true);

        // ── a key read as a template ─────────────────────────────────────────────────────────────

        /// <summary>The holes of a key, left to right: a number slot, an open text slot, a closed one (over a list) or a token of the game, outside its own tags.</summary>
        private List<(int Index, int Length, string Value)> HolesOf(string key, bool outsideTags = true)
        {
            var holes = new List<(int, int, string)>();
            for (int i = 0; i < key.Length; i++)
            {
                // a token of the game the file names is a hole too, its own text its name
                if (TokenAt(key, i, out int tokenEnd))
                {
                    if (!outsideTags || !InsideKeyTag(key, i)) holes.Add((i, tokenEnd - i, key.Substring(i, tokenEnd - i)));
                    i = tokenEnd - 1;
                    continue;
                }
                if (i + 4 >= key.Length || key[i] != '[' || key[i + 1] != '!' || key[i + 3] != '*') continue;
                char kind = key[i + 2];
                if (kind == 'L')
                {
                    if (!ClosedSlotAt(key, i, out int closedEnd, out _, out _, out _)) continue;
                    if (!outsideTags || !InsideKeyTag(key, i)) holes.Add((i, closedEnd - i, key.Substring(i, closedEnd - i)));
                    i = closedEnd - 1;
                    continue;
                }
                if (kind != 'v' && kind != 'T') continue;
                int j = i + 4, digits = j;
                while (j < key.Length && key[j] >= '0' && key[j] <= '9') j++;
                if (j == digits || j >= key.Length || key[j] != ']') continue;
                if (!outsideTags || !InsideKeyTag(key, i)) holes.Add((i, j + 1 - i, key.Substring(i, j + 1 - i)));
                i = j;
            }
            return holes;
        }

        /// <summary>
        /// A closed slot — `[!L*list]`, `[!L*list*]` (one or several entries glued), `[!L*list=other]` (agreeing with another slot) — that
        /// begins at <paramref name="at"/>: the socle's grammar (<c>LineMarkers.ClosedSlotPattern</c>: a name holds none of `] [ : = *`),
        /// read by a scan like the other holes, never by a pattern.
        /// </summary>
        internal static bool ClosedSlotAt(string s, int at, out int end, out string list, out bool repeated, out string agrees)
        {
            end = -1; list = null; repeated = false; agrees = null;
            if (at + 5 >= s.Length || s[at] != '[' || s[at + 1] != '!' || s[at + 2] != 'L' || s[at + 3] != '*') return false;
            int i = at + 4, name = i;
            while (i < s.Length && s[i] != ']' && s[i] != '[' && s[i] != ':' && s[i] != '=' && s[i] != '*') i++;
            if (i == name || i >= s.Length) return false;
            list = s.Substring(name, i - name);
            if (s[i] == '*') { repeated = true; i++; }
            if (i < s.Length && s[i] == '=')
            {
                int other = ++i;
                while (i < s.Length && s[i] != ']' && s[i] != '[' && s[i] != ':' && s[i] != '=' && s[i] != '*') i++;
                if (i == other) return false;
                agrees = s.Substring(other, i - other);
            }
            if (i >= s.Length || s[i] != ']') return false;
            end = i + 1;
            return true;
        }

        /// <summary>
        /// A tag as the key's literals read one: `&lt;`, an optional `/`, a name with no `&lt;`, `&gt;` nor white space, then
        /// either `&gt;` or white space and anything but `&lt;` `&gt;` up to `&gt;`. White space is the socle's.
        /// </summary>
        internal static bool KeyTagAt(string s, int at, out int end, out bool closing)
        {
            end = -1; closing = false;
            if (at >= s.Length || s[at] != '<') return false;
            int i = at + 1;
            if (i < s.Length && s[i] == '/') { closing = true; i++; }
            int name = i;
            while (i < s.Length && s[i] != '<' && s[i] != '>' && !KeyChars.IsSpace(s[i])) i++;
            if (i == name || i >= s.Length) return false;
            if (s[i] != '>')
            {
                // white space, then anything up to the `>`
                while (i < s.Length && s[i] != '<' && s[i] != '>') i++;
                if (i >= s.Length || s[i] != '>') return false;
            }
            end = i + 1;
            return true;
        }

        private static bool InsideKeyTag(string key, int at)
        {
            for (int i = key.IndexOf('<'); i >= 0 && i <= at; i = key.IndexOf('<', i + 1))
                if (KeyTagAt(key, i, out int end, out _) && at < end) return true;
            return false;
        }

        /// <summary>A literal as pattern items: its text exact, each tag of the key standing for a tag of its kind; the tags are noted.</summary>
        private static IList<TemplatePattern.Item> ItemsOf(string literal, List<string> tags, ref string longest)
        {
            var items = new List<TemplatePattern.Item>();
            int at = 0;
            for (int i = literal.IndexOf('<'); i >= 0; i = literal.IndexOf('<', i + 1))
            {
                if (i < at || !KeyTagAt(literal, i, out int end, out bool closing)) continue;
                if (i > at) { string run = literal.Substring(at, i - at); items.Add(TemplatePattern.Item.Of(run)); if (run.Length > longest.Length) longest = run; }
                items.Add(TemplatePattern.Item.Tag(closing));
                tags.Add(literal.Substring(i, end - i));
                at = end;
            }
            if (at < literal.Length) { string run = literal.Substring(at); items.Add(TemplatePattern.Item.Of(run)); if (run.Length > longest.Length) longest = run; }
            return items;
        }

        /// <summary>
        /// A key that holds a hole, cheaply: its anchor (the longest run of fixed text between its tags and its holes) and how much
        /// fixed text it has. No list, no pattern: a text that puts the template forward has it prepared (<see cref="Prepare"/>).
        /// Null for a key with no hole or no fixed text to look for.
        /// </summary>
        private Template ScanTemplate(string key)
        {
            if (key.IndexOf("[!", StringComparison.Ordinal) < 0 && (_tokens.Length == 0 || key.IndexOfAny(_tokenStarts) < 0)) return null;
            int holes = 0, holeLength = 0, runStart = 0, bestStart = 0, bestLength = 0;
            bool onlyClosed = true;   // every hole closed, and no tag
            int i = 0;
            while (i < key.Length)
            {
                int end = -1;
                if (key[i] == '<' && KeyTagAt(key, i, out end, out _)) onlyClosed = false;
                else if (TokenAt(key, i, out end)) { holes++; holeLength += end - i; onlyClosed = false; }
                else if (key[i] == '[' && HoleEnd(key, i, out end)) { holes++; holeLength += end - i; if (key[i + 2] != 'L') onlyClosed = false; }
                else { i++; continue; }
                if (i - runStart > bestLength) { bestStart = runStart; bestLength = i - runStart; }
                i = end; runStart = end;
            }
            if (key.Length - runStart > bestLength) { bestStart = runStart; bestLength = key.Length - runStart; }
            if (holes > 0 && bestLength == 0 && onlyClosed) return new Template { Key = key, Anchor = string.Empty, FixedLength = 0, Anchorless = true };
            if (holes == 0 || bestLength == 0) return null;
            return new Template { Key = key, Anchor = key.Substring(bestStart, bestLength), FixedLength = key.Length - holeLength };
        }

        /// <summary>The end of a hole (`[!v*` or `[!T*` and ASCII digits and `]`, or a closed slot) that begins at <paramref name="at"/>.</summary>
        private static bool HoleEnd(string key, int at, out int end)
        {
            end = -1;
            if (at + 4 < key.Length && key[at + 1] == '!' && key[at + 2] == 'L' && key[at + 3] == '*') return ClosedSlotAt(key, at, out end, out _, out _, out _);
            if (at + 4 >= key.Length || key[at + 1] != '!' || key[at + 3] != '*' || (key[at + 2] != 'v' && key[at + 2] != 'T')) return false;
            int j = at + 4, digits = j;
            while (j < key.Length && key[j] >= '0' && key[j] <= '9') j++;
            if (j == digits || j >= key.Length || key[j] != ']') return false;
            end = j + 1;
            return true;
        }

        /// <summary>How long a span a template may fill: its fixed text and, for each hole, what a hole can hold — but a closed slot of several entries glued, which only the line bounds.</summary>
        private static int Reach(Template t, int maxHole, int line)
        {
            if (t.Repeated) return line;
            // a closed slot holds an entry: no longer than the longest of its list, however long the line's runs of letters are
            int reach = t.FixedLength;
            for (int i = 0; i < t.Order.Count; i++) reach += t.ClosedBound[i] >= 0 ? t.ClosedBound[i] : maxHole;
            return reach;
        }

        /// <summary>The template's pattern, holes and tags, worked out once; false when the key turns out to be no template.</summary>
        private bool Prepare(Template t)
        {
            if (t.Prepared) return !t.Dead;
            t.Prepared = true;
            string key = t.Key;
            var holes = HolesOf(key);
            var order = new List<string>(); var tags = new List<string>(); var touching = new List<int>();
            var literals = new List<IList<TemplatePattern.Item>>(); var kinds = new List<TemplatePattern.HoleKind>(); var sets = new List<ClosedSet>(); var closedBound = new List<int>();
            var fixedText = new StringBuilder();
            string longest = "";
            bool moreLines = false;
            int at = 0;
            foreach (var hole in holes)
            {
                string literal = key.Substring(at, hole.Index - at);
                // two number or text slots touching are kept: each must hold a number or a known text, so the cut is searched (a closed slot
                // needs none: its ends are its entries')
                // (two tokens of the game side by side are not searched: neither is judged by what it holds, so the cut the search already took, at a
                // place the text may be cut, is as good as any other — trying every length of one made 3 s of a line of 600 characters)
                if (literal.Length == 0 && order.Count > 0 && sets[order.Count - 1] == null
                    && !(KindOf(order[order.Count - 1]) == 'G' && KindOf(hole.Value) == 'G')) touching.Add(order.Count - 1);
                literals.Add(ItemsOf(literal, tags, ref longest));
                fixedText.Append(literal);
                bool last = hole.Index + hole.Length == key.Length;
                ClosedSet set = null;
                if (KindOf(hole.Value) == 'v') { kinds.Add(last ? TemplatePattern.HoleKind.SlotOrAny : TemplatePattern.HoleKind.SlotOrLine); if (last) moreLines = true; }
                else if (KindOf(hole.Value) == 'L')
                {
                    ClosedSlotAt(hole.Value, 0, out _, out string list, out bool repeated, out _);
                    set = SetOf(list);
                    // a slot over a list the file does not hold, or holds no entry of that is a line of it, can match nothing
                    if (set == null || set.Count == 0) { t.Dead = true; return false; }
                    kinds.Add(repeated ? TemplatePattern.HoleKind.ClosedRepeated : TemplatePattern.HoleKind.Closed);
                    closedBound.Add(set.Longest);
                    if (repeated) t.Repeated = true;
                }
                else kinds.Add(TemplatePattern.HoleKind.Line);
                if (set == null) closedBound.Add(-1);
                sets.Add(set);
                order.Add(hole.Value);
                at = hole.Index + hole.Length;
            }
            string tail = key.Substring(at);
            literals.Add(ItemsOf(tail, tags, ref longest));
            fixedText.Append(tail);
            string fixedStr = fixedText.ToString();
            // a template whose fixed text holds no letter or digit (`#PlayerName#！`, a slot alone) matches any line ending so
            // (closed slots alone are bounded by their entries: no fixed text is needed to keep them from matching any line)
            if (holes.Count == 0 || (!t.Anchorless && (longest.Length == 0 || !HasContent(Flatten(fixedStr))))) { t.Dead = true; return false; }
            int breaks = 0;
            foreach (char c in fixedStr) if (c == (char)10) breaks++;
            // its edges: a hole at an edge is content (a name, a number); a literal edge is glue when the flattened literal is glue there
            string head = key.Substring(0, holes[0].Index), flatHead = Flatten(head), flatTail = Flatten(tail);
            t.OpensOnHole = holes[0].Index == 0; t.ClosesOnHole = at == key.Length;
            t.OpensOnGlue = !t.OpensOnHole && flatHead.Length > 0 && !IsContent(flatHead, 0);
            t.ClosesOnGlue = !t.ClosesOnHole && flatTail.Length > 0 && !IsContent(flatTail, flatTail.Length - 1);
            t.FirstFlat = flatHead.Length > 0 ? flatHead[0] : '\0'; t.LastFlat = flatTail.Length > 0 ? flatTail[flatTail.Length - 1] : '\0';
            t.AfterFirstHole = literals.Count > 1 && literals[1].Count == 1 ? literals[1][0].Text : null;
            t.ClosedBound = closedBound.ToArray(); t.ClosedSets = sets.ToArray(); t.Order = order; t.Tags = tags; t.Touching = touching.Count > 0 ? touching : null;
            t.Pattern = new TemplatePattern(literals, kinds, sets); t.Breaks = breaks; t.MoreLines = moreLines || tags.Count > 0;
            return true;
        }

        // ── the rung ─────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Rung "token": the translation of the template the line fills, with what the game put in each hole — that text's own
        /// translation when the file has one. Null when no template matches. Several may: the one with the most fixed text wins,
        /// the first met among equals.
        /// </summary>
        public string ByToken(string normalizedText)
        {
            if (string.IsNullOrEmpty(normalizedText)) return null;
            lock (_gate)
            {
                if (_templatesBySequence.Count == 0) return null;
                if (_tokenMemo.TryGet(normalizedText, out var known)) return known;
                string value = ByTokenNow(normalizedText);
                _tokenMemo.Set(normalizedText, value);
                return value;
            }
        }

        // > 0 where no slot composes several words: inside a slot being composed, and the cuts tried between two touching slots
        private int _slotDepth;
        // a slot's several words composed while nothing translates (SlotsHold with `kept`), by the words as shown — the current
        // ByTokenNow call's own: each call its own, the same line answered two ways by turns otherwise
        private Dictionary<string, string> _composedSlots = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <param name="kept">Null: the ladder's rung. Given (nothing translates, <see cref="Keeping"/>): a slot may also hold a word no entry knows, kept as shown and added here.</param>
        private string ByTokenNow(string text, List<string> kept = null)
        {
            var outerSlots = _composedSlots;
            _composedSlots = new Dictionary<string, string>(StringComparer.Ordinal);
            try { return ByTokenMatched(text, kept); }
            finally { _composedSlots = outerSlots; }
        }

        private string ByTokenMatched(string text, List<string> kept)
        {
            // the templates whose anchor the text holds: one pass for those the file entered, a look for the ones that came since
            var ids = new HashSet<int>();
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            _anchors.Candidates(text, ids);
            long afterPass = System.Diagnostics.Stopwatch.GetTimestamp();
            _passTicks += afterPass - start; _passTexts++;
            if (_arrivedTemplates.Count > 0)
            {
                foreach (var arrived in _arrivedTemplates)
                    if (text.IndexOf(arrived.Anchor, StringComparison.Ordinal) >= 0) ids.Add(arrived.Sequence);
                _listTicks += System.Diagnostics.Stopwatch.GetTimestamp() - afterPass; _listAnchorsRead += _arrivedTemplates.Count;
            }
            AnchorlessCandidates(text, ids);
            if (ids.Count == 0) return null;
            var ordered = new List<int>(ids);
            ordered.Sort();

            int breaks = 0;
            foreach (char c in text) if (c == '\n') breaks++;
            bool endsOnBreak = text.Length > 0 && text[text.Length - 1] == '\n';
            var cuts = new Cuts(text);
            Template best = null;
            TemplatePattern.Found bestFound = null;
            List<string> bestKept = null;
            foreach (int id in ordered)
            {
                var template = _templatesBySequence[id];
                if (best != null && template.Specificity <= best.Specificity) continue;
                if (!Prepare(template) || !template.LinesAllow(breaks, endsOnBreak) || !Answering(template.Key, out _)) continue;
                var these = kept != null ? new List<string>() : null;
                var found = MatchSlots(template, text, cuts, ref these);
                    if (found == null) continue;
                best = template; bestFound = found; bestKept = these;
            }
            if (best == null) return null;
            if (kept != null) kept.AddRange(bestKept);
            return Fill(best, bestFound, text);
        }

        /// <summary>
        /// The templates made of closed slots alone that this text could be a run of entries of: long enough for one entry a slot and no longer than
        /// the longest entries allow (unless a slot repeats), beginning with a character an entry of the first slot's list begins with and ending
        /// with one the last's ends with. A necessary condition, never the match.
        /// </summary>
        private void AnchorlessCandidates(string text, HashSet<int> ids)
        {
            if (_anchorless.Count == 0 || text.Length == 0) return;
            foreach (var t in _anchorless)
            {
                if (!Prepare(t)) continue;
                long min = 0, max = 0;
                foreach (var set in t.ClosedSets) { min += set.Shortest; max += set.Longest; }
                if (text.Length < min || (!t.Repeated && text.Length > max)) continue;
                if (!t.ClosedSets[0].BeginsWith(text[0]) || !t.ClosedSets[t.ClosedSets.Length - 1].EndsWith(text[text.Length - 1])) continue;
                ids.Add(t.Sequence);
            }
        }

        /// <summary>
        /// The templates a text may hold a PIECE of — a template from a position to an edge of the same line, a piece of a composed
        /// line as a known entry is: those whose anchor the text holds, the most specific first (the first that matches a span is
        /// the one taken). Null when there is none. Read the way <see cref="ByTokenNow"/> reads them: one pass of the automaton and a
        /// look at the few that arrived since.
        /// </summary>
        private List<Template> TemplatePieces(string text)
        {
            if (_templatesBySequence.Count == 0) return null;
            var ids = new HashSet<int>();
            _anchors.Candidates(text, ids);
            foreach (var arrived in _arrivedTemplates)
                if (text.IndexOf(arrived.Anchor, StringComparison.Ordinal) >= 0) ids.Add(arrived.Sequence);
            if (ids.Count == 0) return null;
            List<Template> found = null;
            foreach (int id in ids)
            {
                var t = _templatesBySequence[id];
                // a template of several lines is the ladder's; a piece lives in one line
                // (and a slot of entries glued is no piece: any run of them from any start to any end is a span, n² of them in a line of n
                // characters — 43 s for a line of 20 000 where every character is an entry. Such a template answers a whole text.)
                if (!Prepare(t) || t.Key.IndexOf((char)10) >= 0 || t.Repeated) continue;
                (found ?? (found = new List<Template>())).Add(t);
            }
            found?.Sort((a, b) => a.Specificity != b.Specificity ? b.Specificity.CompareTo(a.Specificity) : a.Sequence.CompareTo(b.Sequence));
            return found;
        }

        // What a ladder piece's slots may take from the composition: nothing (kept words exist only where nothing translates)
        private static readonly Dictionary<string, string> NoComposedSlots = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// A template matched on a SPAN of a line, its slots holding what the token rung lets them, filled: the translation of that
        /// span, and the words it kept as shown. Null when the template is not that span's. The match is made on the span alone, so
        /// <see cref="Cuts"/> judges a hole at the span's edge against the span, and the composition has judged the span's edges
        /// (an edge of the line's own cut: a word's start and end are never inside a word).
        /// </summary>
        private string TemplateOnSpan(Template t, string span, bool keepWords, out List<string> kept)
        {
            kept = null;
            // A key of two text holes around ONE text (`[!T*0] and [!T*1]`): the match is known without the pattern — the first hole
            // takes the shortest run that lets the text follow it, the last takes the rest. When either cannot be one a hole holds,
            // the span is not the template's (the value alone says it; most spans of a long line fail so)
            if (t.AfterFirstHole != null && t.OpensOnHole && t.ClosesOnHole && t.Order.Count == 2 && KindOf(t.Order[0]) == 'T' && KindOf(t.Order[1]) == 'T' && t.Tags.Count == 0)
            {
                int at = span.IndexOf(t.AfterFirstHole, 1, StringComparison.Ordinal);
                if (at < 0 || at + t.AfterFirstHole.Length >= span.Length) return null;
                if (!OpenHoleMayHold(span.Substring(0, at), keepWords) || !OpenHoleMayHold(span.Substring(at + t.AfterFirstHole.Length), keepWords)) return null;
            }
            kept = keepWords ? new List<string>() : null;
            var outer = _composedSlots;
            _composedSlots = keepWords ? new Dictionary<string, string>(StringComparer.Ordinal) : NoComposedSlots;
            // ONE level: a piece's slot keeps one word, never several composed — the composition already cuts the words around the
            // piece, and a slot composing in its turn made every span of a line a new text to compose
            _slotDepth++;
            try
            {
                var found = MatchSlots(t, span, new Cuts(span), ref kept);
                if (found == null) return null;
                // begun (ended) on a tag by a hole: its value wrapped whole, or the hole took a tag it does not close
                int last = t.Order.Count - 1;
                string firstValue = span.Substring(found.Start[0], found.End[0] - found.Start[0]);
                string lastValue = span.Substring(found.Start[last], found.End[last] - found.Start[last]);
                if (t.OpensOnHole && span.Length > 0 && !IsContent(span, 0) && Inside(firstValue) == null && !IsSlot(firstValue)) return null;
                if (t.ClosesOnHole && span.Length > 0 && !IsContent(span, span.Length - 1) && Inside(lastValue) == null && !IsSlot(lastValue)) return null;
                return Fill(t, found, span);
            }
            finally { _slotDepth--; _composedSlots = outer; }
        }

        /// <summary>Whether a cut at <paramref name="at"/> would fall inside an `[!x*N]` slot of the text: one that opens before it and closes at or after it.</summary>
        private static bool InsideSlot(string text, int at)
        {
            if (at <= 1 || at >= text.Length) return false;
            int open = text.LastIndexOf('[', at - 1);
            if (open < 0 || open + 1 >= text.Length || text[open + 1] != '!') return false;
            int close = text.IndexOf(']', open);
            return close >= at;
        }

        /// <summary>The places a text may be cut, read once from Unicode's line breaking, when a hole is judged.</summary>
        private sealed class Cuts
        {
            private readonly string _text;
            private HashSet<int> _at;
            public Cuts(string text) { _text = text; }
            /// <summary>Whether the text may be cut at <paramref name="at"/>: an edge, glue on a side, or a line-break opportunity.</summary>
            public bool Allow(int at)
            {
                // never inside a slot of the text (`[!v*0]` is one value, not a `[` and the rest): the text next to punctuation could be cut anywhere
                if (InsideSlot(_text, at)) return false;
                if (at <= 0 || at >= _text.Length || !IsContent(_text, at - 1) || !IsContent(_text, at)) return true;
                if (_at == null) { _at = new HashSet<int>(); foreach (var o in LineBreaker.Opportunities(_text)) _at.Add(o.Key); }
                return _at.Contains(at);
            }
        }

        /// <summary>
        /// The template's match on a text, its holes holding what the rung lets them (SlotsHold) — at two slots touching, every cut
        /// tried, shortest first, until each holds a number or a known text. Null when none does.
        /// </summary>
        private TemplatePattern.Found MatchSlots(Template t, string text, Cuts cuts, ref List<string> kept)
        {
            var these = kept != null ? new List<string>() : null;
            var found = t.Pattern.Find(text, allow: cuts.Allow);
            if (found != null && SlotsHold(t, text, found, cuts, these)) { kept = these; return found; }
            if (t.Touching == null || found == null) return null;
            // every hole takes at least one character: a cut's match is one of the template's, and a cut hole is never longer
            // than the text's longest line
            int longestLine = 0;
            for (int from = 0; from < text.Length;)
            {
                int end = text.IndexOf('\n', from);
                if (end < 0) end = text.Length;
                longestLine = Math.Max(longestLine, end - from);
                from = end + 1;
            }
            foreach (int hole in t.Touching)
                for (int length = 1; length <= longestLine && length < text.Length; length++)
                {
                    var cut = t.Pattern.Find(text, hole, length, cuts.Allow);
                    if (cut == null) continue;
                    // each cut a number or a known text, never several words composed: every length would make the slot a new text
                    // to compose — one letter of 733 characters was 415 of them, 27 s of a frozen game in the prototype
                    these = kept != null ? new List<string>() : null;
                    bool holds;
                    _slotDepth++;
                    try { holds = SlotsHold(t, text, cut, cuts, these); }
                    finally { _slotDepth--; }
                    if (holds) { kept = these; return cut; }
                }
            return null;
        }

        /// <summary>Whether every hole holds what its kind may: see the rung's remarks.</summary>
        private bool SlotsHold(Template t, string text, TemplatePattern.Found found, Cuts cuts, List<string> kept = null)
        {
            for (int i = 0; i < t.Order.Count; i++)
            {
                int start = found.Start[i], end = found.End[i];
                // a closed hole holds an entry of its list: the search took it as one, and each end where the text may be cut
                char kind = KindOf(t.Order[i]);
                if (kind == 'L') continue;
                string hole = text.Substring(start, end - start);
                // a token of the game holds what the game's code computes (a number, a name, a text), wrapped whole in tags or bare, and never the
                // line's own markup with text around it (`{x2} the {x1}!` took `<color=...>Vladimir: </color>Ah, I have two. For` of a dialogue the
                // file knows whole: the prototype's measure, 2026-10-31). Its ends are where the line may be cut: never inside a word.
                if (kind == 'G')
                {
                    // a value made of white space alone is no value: the game's code puts a name, a number or a text there, and the template that is made of
                    // the same words glued (`Deliver[amount][cargoType]` over `Deliver 5 Wood`) must not take the space between them for the first one
                    if (string.IsNullOrWhiteSpace(hole)) return false;
                    if (IsSlot(Inside(hole) ?? hole) || IsVariableSlot(Inside(hole) ?? hole)) continue;
                    if (Inside(hole) == null && hole.IndexOfAny(TagSigns) >= 0) return false;
                    if (!cuts.Allow(start) || !cuts.Allow(end)) return false;
                    continue;
                }
                if (kind == 'T')
                {
                    // an open text slot holds a text the file translates, or a variable the mod declares
                    if (IsVariableSlot(Inside(hole) ?? hole)) continue;
                    if (TextOf(hole) != null && cuts.Allow(start) && cuts.Allow(end)) continue;
                    // BENCH SWITCH, off in the game: nothing translates, and the hole holds a name no file knows — ONE whole word, as a hole of
                    // a number keeps it (analyse/smart-suivi-mod.md, "un trou OUVERT qui garde un nom"). One word is a run of content with no
                    // glue and no sign in it, so a value that holds markup with words around it is never one (the game's own token taking a
                    // sentence — `{x2} the {x1}!`, Dawn 2026-10-31 — needs several words: not kept here).
                    if (kept != null && OpenHolesKeep && TextOf(hole) == null
                        && IsOneWord(Inside(hole) ?? hole) && cuts.Allow(start) && cuts.Allow(end)) { kept.Add(Inside(hole) ?? hole); continue; }
                    return false;
                }
                // a value the game wrapped in its tags is judged by its inside
                string value = Inside(hole) ?? hole;
                if (IsSlot(value) || IsVariableSlot(value)) continue;
                if (Answering(value, out _) || EdgedLine(value, out _))
                {
                    if (!cuts.Allow(start) || !cuts.Allow(end)) return false;
                    continue;
                }
                // no letter at all, no digit, no markup: what the game shows in place of a number (`-`), shown as it is
                string trimmed = KeyChars.Trim(value);
                if (!string.IsNullOrEmpty(trimmed) && !HasLetter(value) && !HasDigit(value) && value.IndexOfAny(MarkupSigns) < 0) continue;
                // nothing translates: a word no entry knows is kept as shown — ONE whole word of the text, never the end or the
                // start of one (`atériau` of `Matériau`)
                if (kept != null && IsOneWord(value) && cuts.Allow(start) && cuts.Allow(end)) { kept.Add(value); continue; }
                // …or several words, between the template's own text on both sides, composed of what the file knows and words kept
                // one by one: never a slot at the line's edge (it could swallow a sentence), never one holding a line break (a
                // whole line of the text is the line's own), never a name with a number or a slot in it (a date's numbers and their
                // units are its own template's), and ONE level: inside a slot being composed no slot composes in turn
                if (kept != null && _slotDepth == 0 && value.IndexOf((char)10) < 0 && !HasDigit(value) && value.IndexOf("[!", StringComparison.Ordinal) < 0
                    && cuts.Allow(start) && cuts.Allow(end) && start > 0 && end < text.Length)
                {
                    _slotDepth++;
                    string composedValue;
                    List<string> keptInside;
                    try { composedValue = Keeping(value, out keptInside); }
                    finally { _slotDepth--; }
                    if (composedValue != null)
                    {
                        _composedSlots[value] = composedValue;
                        kept.AddRange(keptInside);
                        continue;
                    }
                }
                return false;
            }
            return true;
        }

        /// <summary>
        /// Whether an open hole could hold this value at all, judged on the value alone (where the hole stands in the text is judged
        /// after, by <see cref="Cuts"/>): the necessary part of what SlotsHold asks of an open hole, said where the composition
        /// needs it before it tries the spans that would each ask it again.
        /// </summary>
        private bool OpenHoleMayHold(string hole, bool keeping)
            => IsVariableSlot(Inside(hole) ?? hole) || TextOf(hole) != null || (keeping && OpenHolesKeep && IsOneWord(Inside(hole) ?? hole));

        /// <summary>A run of content with a letter and no glue in it: one word as the composition cuts them.</summary>
        private static bool IsOneWord(string s)
        {
            if (string.IsNullOrEmpty(s) || !HasLetter(s)) return false;
            for (int i = 0; i < s.Length; i++) if (!IsContent(s, i)) return false;
            return true;
        }

        /// <summary>Bench only (see <see cref="SlotsHold"/>): an open hole may keep ONE whole word no entry knows, when nothing translates.</summary>
        internal bool OpenHolesKeep;

        private static bool HasDigit(string s)
        {
            for (int i = 0; i < s.Length; i++) if (UnicodeInfo.CategoryOf(s, i) == UnicodeCategory.DecimalDigitNumber) return true;
            return false;
        }

        /// <summary>The text's translation as the ladder gives it: the file's line, else the same words under other tags, a template, then the pieces.</summary>
        private string TextOf(string value)
        {
            if (Answering(value, out var own)) return own.ShownOrValue;
            if (_textDepth > 0) return null;
            if (_textOfMemo.TryGet(value, out var known)) return known;
            string answer;
            _textDepth++;
            try { answer = ByMarkup(value) ?? ByTokenNow(value) ?? Composed(value, out _); }
            finally { _textDepth--; }
            _textOfMemo.Set(value, answer);
            return answer;
        }

        // ── filling ──────────────────────────────────────────────────────────────────────────────

        /// <summary>The template's translation with what the line holds in each hole.</summary>
        private string Fill(Template t, TemplatePattern.Found found, string text)
        {
            var filled = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < t.Order.Count; i++)
            {
                if (filled.ContainsKey(t.Order[i]) || KindOf(t.Order[i]) == 'L') continue;   // (a closed slot is filled by its translation's own, below)
                string value = text.Substring(found.Start[i], found.End[i] - found.Start[i]);
                // a text the file translates (`[!T*0]`): its translation, by the ladder's own rungs
                if (KindOf(t.Order[i]) == 'T') { filled[t.Order[i]] = TextOf(value) ?? value; continue; }
                // a slot of the line stays a slot (the mod gives its number back); a value with no letter is shown as it is
                string inside = Inside(value);
                string core = inside ?? value;
                string replaced = null;
                // the entry as the line holds it first, with its own tags
                if (inside != null && !IsSlot(core) && HasLetter(core) && Answering(value, out var whole)) replaced = whole.ShownOrValue;
                else if (!IsSlot(core) && HasLetter(core) && Answering(core, out var own))
                    replaced = inside == null ? own.ShownOrValue : value.Substring(0, value.IndexOf(inside, StringComparison.Ordinal)) + own.ShownOrValue + value.Substring(value.IndexOf(inside, StringComparison.Ordinal) + inside.Length);
                // a token's value no line of the file holds but a template or the pieces answer (a name the game builds from a family name and a title)
                else if (KindOf(t.Order[i]) == 'G' && !IsSlot(core) && HasLetter(core) && TextOf(core) is string named)
                    replaced = inside == null ? named : value.Substring(0, value.IndexOf(inside, StringComparison.Ordinal)) + named + value.Substring(value.IndexOf(inside, StringComparison.Ordinal) + inside.Length);
                // its edges are the game's layout: the line looked up without them, given them back
                else if (inside == null && !IsSlot(core) && EdgedLine(core, out string edged)) replaced = edged;
                // several words composed with some kept as shown (SlotsHold, nothing translates)
                else if (!IsSlot(core) && _composedSlots.TryGetValue(core, out var composedSlot))
                    replaced = inside == null ? composedSlot : value.Substring(0, value.IndexOf(inside, StringComparison.Ordinal)) + composedSlot + value.Substring(value.IndexOf(inside, StringComparison.Ordinal) + inside.Length);
                filled[t.Order[i]] = replaced ?? value;
            }
            string translation = TagMarks(t, _store[t.Key].ShownOrValue);
            if (!FillClosed(t, found, text, translation, filled)) return null;
            return ShownTagsBack(t, found, Apply(translation, filled));
        }

        /// <summary>
        /// The translation with the key's valued tags set aside as MARKS (`&lt;+k&gt;`, shaped as a tag), each key tag used
        /// once, in order: the shown tags go in their place AFTER the holes are filled (a shown tag may hold a number slot).
        /// </summary>
        private static string TagMarks(Template t, string translation)
        {
            if (translation == null || t.Tags.Count == 0 || translation.IndexOf('<') < 0) return translation;
            var used = new bool[t.Tags.Count];
            var sb = new StringBuilder(translation.Length);
            int at = 0;
            for (int i = translation.IndexOf('<'); i >= 0; i = translation.IndexOf('<', i + 1))
            {
                if (i < at || !KeyTagAt(translation, i, out int end, out _)) continue;
                string tag = translation.Substring(i, end - i);
                int k = -1;
                for (int j = 0; j < t.Tags.Count && k < 0; j++) if (!used[j] && t.Tags[j] == tag) k = j;
                if (k < 0) continue;
                used[k] = true;
                sb.Append(translation, at, i - at).Append('<').Append((char)(0xE200 + k)).Append('>');
                at = end;
            }
            return sb.Append(translation, at, translation.Length - at).ToString();
        }

        private static string ShownTagsBack(Template t, TemplatePattern.Found found, string filled)
        {
            if (filled == null || t.Tags.Count == 0) return filled;
            for (int k = 0; k < t.Tags.Count; k++) filled = filled.Replace("<" + (char)(0xE200 + k) + ">", found.Tags[k]);
            return filled;
        }

        /// <summary>The translation with the holes filled; a slot's text that touches a letter of the translation is spaced where the language spaces what the source glues.</summary>
        private string Apply(string translation, Dictionary<string, string> filled)
        {
            bool Word(char c) => TextNormalization.IsWordCategory(UnicodeInfo.CategoryOf(c));
            bool Digit(char c) => UnicodeInfo.CategoryOf(c) == UnicodeCategory.DecimalDigitNumber;
            // the translation cut at its holes (`[!v*N]`, `[!T*N]`)
            var segments = new List<(string Text, bool Slot)>();
            int at = 0;
            foreach (var hole in HolesOf(translation, outsideTags: false))
            {
                if (hole.Index > at) segments.Add((translation.Substring(at, hole.Index - at), false));
                segments.Add((filled.TryGetValue(hole.Value, out var v) ? v : hole.Value, true));
                at = hole.Index + hole.Length;
            }
            if (at < translation.Length) segments.Add((translation.Substring(at), false));
            // a hole's text that brings a space the translation already writes beside it: the translation's wins, the value's goes
            for (int k = 1; k < segments.Count; k++)
            {
                if (!(segments[k].Slot || segments[k - 1].Slot)) continue;
                string before = segments[k - 1].Text, here = segments[k].Text;
                if (before.Length == 0 || here.Length == 0 || !UnicodeInfo.IsWhiteSpace(before[before.Length - 1]) || !UnicodeInfo.IsWhiteSpace(here[0])) continue;
                if (segments[k].Slot) { int s = 0; while (s < here.Length && UnicodeInfo.IsWhiteSpace(here[s])) s++; segments[k] = (here.Substring(s), true); }
                else { int e = before.Length; while (e > 0 && UnicodeInfo.IsWhiteSpace(before[e - 1])) e--; segments[k - 1] = (before.Substring(0, e), true); }
            }
            if (Spacing() <= 0) return string.Concat(segments.Select(g => g.Text));
            var sb = new StringBuilder();
            for (int k = 0; k < segments.Count; k++)
            {
                // a word against a word, or against a number: never two numbers
                if (k > 0 && (segments[k].Slot || segments[k - 1].Slot) && LastShown(sb.ToString()) is char l
                    && FirstShown(string.Concat(segments.Skip(k).Select(g => g.Text))) is char f
                    && (Word(l) || Digit(l)) && (Word(f) || Digit(f)) && !(Digit(l) && Digit(f)))
                    sb.Append(' ');
                sb.Append(segments[k].Text);
            }
            return sb.ToString();
        }
    }
}
