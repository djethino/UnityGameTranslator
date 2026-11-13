using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// The lines a translations.json yields, and what reading them says about the file itself.
    ///
    /// 🔴 **What is decided here is which translation a player ends up with**, and every branch can
    /// lose one silently. A key normalised differently on two machines becomes two keys and the
    /// game shows the untranslated one. A duplicate resolved the wrong way replaces somebody's own
    /// wording with a model's. An interface line left in the game's file is counted, hashed, merged
    /// and uploaded to everybody as if it were part of the game.
    ///
    /// 🔴 **The one that costs the most is the duplicate rule**, because it is invisible: two keys
    /// that differ only in their line endings collapse into one, and only the higher tag survives —
    /// **H over V over A**, a person over a review over a model. Backwards, a translation somebody
    /// typed is quietly replaced by one nobody read, in a file that is then shared.
    ///
    /// ⚠ <see cref="NeedsRewrite"/> is not cosmetic. Reading a file can change what it should
    /// contain — a legacy string turned into an entry, a key normalised, an interface line taken
    /// out — and if nobody writes it back the same repair happens at every launch, on a file that
    /// keeps travelling as it was.
    ///
    /// ⚠ **Pure by contract**: parsed JSON in, entries out. No disk, no statics, no logging. It is
    /// the first slice of separating READING the translation file from APPLYING it — see
    /// analyse/plan-prealables-couches.md, step 6.
    ///
    /// Cut out of TranslatorCore.LoadCache on 2026-09-08.
    /// </summary>
    public sealed class TranslationFileEntries
    {
        /// <summary>
        /// The largest index a capture order may carry: JavaScript's exact-integer ceiling.
        ///
        /// ⚠ Not arbitrary — the file is read by the website too, in a browser, where anything
        /// above this stops being the number it was written as.
        /// </summary>
        public const long MaxOrderIndex = 9007199254740991L;

        /// <summary>The game's lines, by normalised key.</summary>
        public LineSet Entries { get; } = new LineSet();

        /// <summary>
        /// Interface lines found where they no longer belong. Null while there are none.
        ///
        /// 🔴 Taken out BEFORE anything counts, hashes or merges them. What becomes of them is
        /// somebody else's decision — they may belong to this install's interface file, or they may
        /// have arrived inside somebody else's translation.
        /// </summary>
        public Dictionary<string, TranslationEntry> StrandedModUi { get; private set; }

        /// <summary>True when reading changed what the file should hold, so it has to be written back.</summary>
        public bool NeedsRewrite { get; private set; }

        /// <summary>
        /// Read every line of a parsed translation file. Metadata, and whatever else is not a line,
        /// is left to whoever asked (<see cref="IsLine"/>); this only takes the lines.
        /// </summary>
        public static TranslationFileEntries ReadAll(JObject file)
        {
            var read = new TranslationFileEntries();
            if (file == null) return read;

            // The format the file declares travels with its lines (LineSet): a merge needs it to tell
            // "this side holds no mark" from "this side removed it".
            read.Entries.Format = TranslationFormat.OfFile(
                file["_engine_version"] != null && file["_engine_version"].Type == JTokenType.Integer
                    ? (int?)file["_engine_version"].Value<int>() : null);

            foreach (var property in file.Properties())
            {
                if (!IsLine(property.Name, property.Value)) continue;
                read.Read(property.Name, property.Value);
            }

            return read;
        }

        /// <summary>
        /// Is this entry of a parsed file a line of the game's text — the socle's rule
        /// (<see cref="TranslationFileKeys.IsLine"/>), its value's shape read here.
        ///
        /// 🔴 Every reader of a raw translation file in the mod asks THIS, never « starts with an
        /// underscore » (2026-10-09): a game's text can begin with one, and the prefix rule wrote the
        /// line, dropped it at the next load and sent it to the model again at every launch.
        /// </summary>
        public static bool IsLine(string name, JToken value)
            => TranslationFileKeys.IsLine(name, value is JObject line && line["v"] != null);

        /// <summary>
        /// Read one line: its key, its value, and where it belongs.
        /// </summary>
        public void Read(string key, JToken value)
        {
            if (key == null || value == null) return;

            // Normalize key line endings for cross-platform consistency
            string normalizedKey = TextNormalization.NormalizeLineEndings(key);

            var entry = ReadLine(value, readIndex: true, out bool wasBareString);
            if (entry == null) return;
            if (wasBareString) NeedsRewrite = true;

            // 🔴 An interface line has no business in this file any more. It is taken out here —
            // before anything counts, hashes or merges it — and what becomes of it is settled by
            // the caller, once the ancestor is known.
            if (entry.Tag == ModUi.Tag)
            {
                if (StrandedModUi == null) StrandedModUi = new Dictionary<string, TranslationEntry>();
                StrandedModUi[normalizedKey] = entry;
                NeedsRewrite = true;   // the file will be rewritten without it
                return;
            }

            // Two keys that differed only in their line endings are now one.
            if (Entries.TryGetValue(normalizedKey, out var existing))
            {
                // 🔴 **The socle's ladder, because this is the socle's question.** A second one
                // lived here — H > V > anything else — and it disagreed with Merge.PriorityOf on
                // two tags, in both directions:
                //
                //  · a REFUSAL (S) ranked with the machine's work, so a model's output won over a
                //    line somebody had deliberately marked to be left alone. The socle ranks a
                //    refusal with a hand translation, because it is the same thing: a person
                //    deciding about that line;
                //  · a CAPTURE (H with nothing in it) ranked at the TOP, so an empty entry beat a
                //    real translation and the translation was lost. The socle ranks that pair
                //    below everything, which is why it takes the value and not the tag alone.
                //
                // ⚠ M never reaches here — an interface line is taken out above, before anything
                // counts, hashes or merges it.
                if (Merge.PriorityOf(entry.Tag, entry.Value) > Merge.PriorityOf(existing.Tag, existing.Value))
                {
                    Entries[normalizedKey] = entry;
                    NeedsRewrite = true;
                }
                // Otherwise keep existing (higher or same priority)
            }
            else
            {
                Entries[normalizedKey] = entry;
            }

            // The key on disk is not the key in memory, so the file is out of date.
            if (normalizedKey != key) NeedsRewrite = true;
        }

        /// <summary>
        /// Write the lines into a file being built, after whatever metadata it already carries.
        ///
        /// 🔴 **The mirror of <see cref="ReadAll"/>, and the pair is what has to hold.** Anything
        /// this writes that reading does not give back is work lost the next time the file is
        /// opened — silently, since nothing compares the two.
        ///
        /// ⚠ **Sorted by key**, so two saves of the same content produce the same bytes. The file
        /// is diffed by people, merged, and its hash is compared with the server's; a dictionary's
        /// order would make every save look like a change.
        ///
        /// ⚠ **An absent index is OMITTED, never written as null.** The website refuses `"i": null`
        /// outright, so a file carrying one cannot be published at all — and the person is told
        /// their upload is invalid, not that a line has no capture order.
        /// </summary>
        public static void WriteInto(JObject output, IDictionary<string, TranslationEntry> entries)
        {
            if (output == null || entries == null) return;

            var keys = new List<string>(entries.Keys);
            keys.Sort(System.StringComparer.Ordinal);

            foreach (string key in keys)
                output[key] = WriteLine(entries[key], withIndex: true);
        }

        // ── ONE reader and ONE writer of a line ────────────────────────────────────────────────
        //
        // 🔴 Every line this mod reads from a file — the game's translation, the ancestor, the Main's
        // ancestor, somebody else's download — goes through ReadLine; every line it writes — the
        // file, the upload, the ancestors — through WriteLine. Two readers and two writers is how
        // the fields of the format 2 were lost at sixteen places: a reader that does not read
        // them and a writer that does not write them are the same defect.

        /// <summary>
        /// One line of a file. Null for what is not a line (a value of another type); the bare
        /// string of the very first format is read as a machine line and said (<paramref name="wasBareString"/>).
        ///
        /// 🔴 A field of the format 2 of the wrong shape is a FILE that is not well formed, and
        /// says so (<see cref="FormatException"/> — the loader sets such a file aside rather than
        /// writing it back without the field). Nothing here drops it quietly.
        /// </summary>
        /// <param name="readIndex">False for an ancestor, which has never carried the capture order.</param>
        public static TranslationEntry ReadLine(JToken value, bool readIndex, out bool wasBareString)
        {
            wasBareString = false;
            if (value == null) return null;

            if (value.Type == JTokenType.Object)
            {
                // {"v": "value", "t": "A", "i": 123, …fields of the format 2}
                var obj = (JObject)value;
                return new TranslationEntry
                {
                    // Normalize value line endings too
                    Value = TextNormalization.NormalizeLineEndings(obj["v"]?.ToString() ?? ""),
                    Tag = obj["t"]?.ToString() ?? "A",
                    Index = readIndex ? ReadIndex(obj["i"]) : null,
                    Fields = ReadFields(obj),
                };
            }

            if (value.Type == JTokenType.String)
            {
                // Legacy format: a bare string. Read, then written back in the current shape.
                wasBareString = true;
                return new TranslationEntry
                {
                    Value = TextNormalization.NormalizeLineEndings(value.ToString()),
                    Tag = "A",  // Default to AI for legacy data
                };
            }

            return null;
        }

        /// <summary>
        /// One line as the file holds it: v, t, the capture order, then the fields of the format 2 in the
        /// order the schema lists them (term, forms, use, class, oracle, links, unlinked), each only
        /// when it holds something. A line of the format 1 writes exactly what it always wrote.
        /// </summary>
        /// <param name="withIndex">False for an ancestor.</param>
        public static JObject WriteLine(TranslationEntry entry, bool withIndex)
        {
            var line = new JObject
            {
                ["v"] = entry.Value,
                // The cache always carries a tag; without one a line is machine output, which
                // is what every line was before tags existed.
                ["t"] = entry.Tag ?? "A",
            };

            // ⚠ An absent index is OMITTED, never written as null. The website refuses `"i": null`
            // outright, so a file carrying one cannot be published at all.
            if (withIndex && entry.Index.HasValue) line["i"] = entry.Index.Value;

            if (entry.Fields != null) WriteFields(line, entry.Fields);
            return line;
        }

        private static LineFields ReadFields(JObject line)
        {
            // The ordinary line: not one of the seven names is there. Checked first, by lookup, so a
            // file of the format 1 pays seven failed lookups per line and allocates nothing.
            if (!line.ContainsKey("term") && !line.ContainsKey("forms") && !line.ContainsKey("use")
                && !line.ContainsKey("class") && !line.ContainsKey("oracle") && !line.ContainsKey("links")
                && !line.ContainsKey("unlinked"))
                return null;

            bool term = false;
            if (line.TryGetValue("term", out var termToken))
            {
                if (termToken.Type != JTokenType.Boolean) throw Malformed("term", "true");
                term = termToken.Value<bool>();
            }

            var forms = line.TryGetValue("forms", out var formsToken) ? PairsOf(formsToken, "forms") : null;
            var klass = line.TryGetValue("class", out var classToken) ? PairsOf(classToken, "class") : null;

            string oracle = null;
            if (line.TryGetValue("oracle", out var oracleToken))
            {
                if (oracleToken.Type != JTokenType.String) throw Malformed("oracle", "a string");
                oracle = oracleToken.Value<string>();
            }

            List<KeyValuePair<string, LineUse>> use = null;
            if (line.TryGetValue("use", out var useToken))
            {
                if (!(useToken is JObject useObject)) throw Malformed("use", "an object");
                use = new List<KeyValuePair<string, LineUse>>();
                foreach (var p in useObject.Properties())
                {
                    var one = new LineUse();
                    if (p.Value.Type == JTokenType.String) one.Form = p.Value.Value<string>();
                    else if (p.Value is JObject) one.ByClass = PairsOf(p.Value, "use");
                    // null: a use that holds nothing is written as JSON null, and read back as one.
                    else if (p.Value.Type != JTokenType.Null) throw Malformed("use", "a form or an object of forms");
                    use.Add(new KeyValuePair<string, LineUse>(p.Name, one));
                }
            }

            List<LineLink> links = null;
            if (line.TryGetValue("links", out var linksToken))
            {
                if (!(linksToken is JArray linksArray)) throw Malformed("links", "an array");
                links = new List<LineLink>(linksArray.Count);
                foreach (var item in linksArray)
                {
                    if (!(item is JObject link)) throw Malformed("links", "an array of objects");
                    links.Add(new LineLink
                    {
                        To = Text(link, "to"), Form = Text(link, "form"), Case = Text(link, "case"),
                        By = Text(link, "by"), Was = Text(link, "was"), Own = Text(link, "own"),
                    });
                }
            }

            List<string> unlinked = null;
            if (line.TryGetValue("unlinked", out var unlinkedToken))
            {
                if (!(unlinkedToken is JArray unlinkedArray)) throw Malformed("unlinked", "an array");
                unlinked = new List<string>(unlinkedArray.Count);
                foreach (var item in unlinkedArray)
                {
                    if (!(item is JObject refused)) throw Malformed("unlinked", "an array of objects");
                    unlinked.Add(Text(refused, "to") ?? "");
                }
            }

            var fields = new LineFields(term, forms, use, klass, oracle, links, unlinked);
            return fields.IsEmpty ? null : fields;
        }

        private static void WriteFields(JObject line, LineFields fields)
        {
            if (fields.Term) line["term"] = true;

            if (fields.Forms != null) line["forms"] = PairsObject(fields.Forms);

            if (fields.Use != null)
            {
                var use = new JObject();
                foreach (var one in fields.Use)
                {
                    if (one.Value.ByClass != null && one.Value.ByClass.Count > 0) use[one.Key] = PairsObject(one.Value.ByClass);
                    else if (one.Value.Form != null) use[one.Key] = one.Value.Form;
                    else use[one.Key] = JValue.CreateNull();
                }
                line["use"] = use;
            }

            if (fields.Class != null) line["class"] = PairsObject(fields.Class);
            if (fields.Oracle != null) line["oracle"] = fields.Oracle;

            if (fields.Links != null)
            {
                var links = new JArray();
                foreach (var link in fields.Links)
                {
                    var one = new JObject();
                    if (link.To != null) one["to"] = link.To;
                    if (link.Form != null) one["form"] = link.Form;
                    if (link.Case != null) one["case"] = link.Case;
                    if (link.By != null) one["by"] = link.By;
                    if (link.Was != null) one["was"] = link.Was;
                    if (link.Own != null) one["own"] = link.Own;
                    links.Add(one);
                }
                line["links"] = links;
            }

            if (fields.Unlinked != null)
            {
                var refused = new JArray();
                foreach (var key in fields.Unlinked) refused.Add(new JObject { ["to"] = key });
                line["unlinked"] = refused;
            }
        }

        private static List<KeyValuePair<string, string>> PairsOf(JToken token, string name)
        {
            if (!(token is JObject obj)) throw Malformed(name, "an object of texts");
            var list = new List<KeyValuePair<string, string>>(obj.Count);
            foreach (var p in obj.Properties())
            {
                if (p.Value.Type != JTokenType.String) throw Malformed(name, "an object of texts");
                list.Add(new KeyValuePair<string, string>(p.Name, LineEndings.ToLf(p.Value.Value<string>())));
            }
            return list;
        }

        private static JObject PairsObject(IReadOnlyList<KeyValuePair<string, string>> pairs)
        {
            var obj = new JObject();
            foreach (var pair in pairs) obj[pair.Key] = pair.Value;
            return obj;
        }

        private static string Text(JObject obj, string name)
        {
            if (!obj.TryGetValue(name, out var token)) return null;
            if (token.Type != JTokenType.String) throw Malformed(name, "a string");
            // LF alone in every text a line holds, the link's own words included (Common.LineEndings).
            return LineEndings.ToLf(token.Value<string>());
        }

        private static FormatException Malformed(string field, string expected) =>
            new FormatException("A line's \"" + field + "\" must be " + expected + ".");

        /// <summary>How many lines were given an index they did not have.</summary>
        public int Backfilled { get; private set; }

        /// <summary>
        /// Give a capture-order index to every line that has none, and say what the next one is.
        ///
        /// 🔴 **Deterministic, and that is the whole requirement.** Two machines reading the same
        /// file must produce the same indices, or the editors list the same translation in two
        /// different orders and a line moves whenever somebody else opens it. So the lines with no
        /// index are sorted by their KEY, ordinal — not by whatever order a dictionary happened to
        /// hand them over, which is not a promise any runtime makes.
        ///
        /// ⚠ **It costs nothing in sync**: `i` is excluded from the content hash, on the mod and on
        /// the site alike. Backfilling a thousand lines does not make a file look changed to the
        /// server — but it DOES have to be written, or the same thousand are backfilled again at
        /// the next launch.
        ///
        /// ⚠ New indices start above the highest one already there, never at one: an index is a
        /// position in the order lines were captured, and reusing a number would put a new line
        /// where an old one already sits.
        /// </summary>
        public long AssignMissingIndices()
        {
            long highest = 0;
            List<string> missing = null;

            foreach (var entry in Entries)
            {
                if (entry.Value.Index.HasValue)
                {
                    if (entry.Value.Index.Value > highest) highest = entry.Value.Index.Value;
                }
                else
                {
                    if (missing == null) missing = new List<string>();
                    missing.Add(entry.Key);
                }
            }

            long next = highest + 1;
            if (missing == null) return next;

            missing.Sort(System.StringComparer.Ordinal);
            foreach (string key in missing) Entries[key].Index = next++;

            Backfilled = missing.Count;
            NeedsRewrite = true;
            return next;
        }

        /// <summary>
        /// A capture-order index, or nothing when the file does not carry a usable one.
        ///
        /// ⚠ Anything outside 1..<see cref="MaxOrderIndex"/> is read as ABSENT rather than clamped:
        /// an index is a position in a sequence, and inventing one puts a line somewhere its author
        /// never put it. Absent is a state the rest of the mod already handles — it backfills.
        /// </summary>
        public static long? ReadIndex(JToken token)
        {
            if (token == null || token.Type != JTokenType.Integer) return null;

            // A JSON integer is held as a long (as read from text) or an int (as built in memory);
            // beyond a long it is a BigInteger, which no index can be — absent, recognised rather
            // than caught.
            object raw = (token as JValue)?.Value;
            long value;
            if (raw is long asLong) value = asLong;
            else if (raw is int asInt) value = asInt;
            else return null;
            return (value >= 1 && value <= MaxOrderIndex) ? value : (long?)null;
        }
    }
}
