using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// A translation file of the format 2 goes through the mod and comes out the same.
    ///
    /// 🔴 **The mod loads translations.json into a cache, works on it and writes it back, and every one
    /// of those steps used to rebuild a line from its words, its tag and its capture order alone.**
    /// A file carrying terms, written forms, uses and links, loaded by that mod and saved once, came
    /// out without them — and was then sent to everybody who downloads it. These checks replay the
    /// sequences on real files in a temporary folder and compare TEXT: what leaves must be what came
    /// in, byte for byte, except what the mod is allowed to change.
    ///
    /// ⚠ What the mod may change: the capture order of a line that had none (<c>i</c>), the stamps
    /// (<c>_source</c>, <c>_local_changes</c>) and whitespace — the document is written whole, indented
    /// like every save. What it may not change: a field of a line, a key, an unknown name.
    ///
    /// ⚠ The document is assembled here the way <c>TranslatorCore.PrepareSave</c> assembles it
    /// (version, identity, stamps, what the mod does not understand, lines). That method reads the
    /// game's live state and cannot be linked: this replays its ORDER, not its code.
    /// </summary>
    internal static class Format2FileChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            TheFileComesOutAsItWentIn(check);
            AFormat1FileIsUntouched(check);
            ADownloadThenASave(check);
            WhatIsNotUnderstoodIsKept(check);
            TheAncestor(check);
            TheHashIsTheSocles(check);
            TheCountOfChanges(check);
            WhenALineIsCopied(check);
            WhenAFieldIsMalformed(check);
            TheStampIsOfTheContent(check);
            LineEndingsAreTheSocles(check);
            WhenAFileIsMergedWithItself(check);
            WhenTheSocleSettlesAFieldsOfALine(check);
            TheKeptHash(check);
        }

        // ── The fixture, built by hand — never by the code under check ─────────────────────

        /// <summary>
        /// Every field of the format 2, on lines of every kind, in the order the mod writes a file:
        /// version, identity, stamps, what the mod does not understand, then the lines sorted by key
        /// (ordinal, so the bracket and the underscore fall after the capitals).
        /// </summary>
        internal static JObject Format2File(Action<JObject> change = null)
        {
            var file = new JObject
            {
                ["_engine_version"] = 2,
                ["_uuid"] = "abc-123",
                ["_source_language"] = "en",
                ["_target_language"] = "fr",
                ["_source"] = new JObject { ["hash"] = new string('a', 64), ["site_id"] = 12 },
                // The lists a game extraction holds: the mod does not read them, and must not lose them.
                ["_lists"] = new JObject
                {
                    ["colors"] = new JObject
                    {
                        ["values"] = new JArray("Red", "Blue"),
                        ["join"] = ", ",
                        ["witnesses"] = 3,
                    },
                },
                // A name no version of this mod has met: a newer writer's.
                ["_future_thing"] = new JObject { ["a"] = 1, ["b"] = new JArray(true, null) },
                ["Not enough Star Coins!"] = new JObject
                {
                    ["v"] = "Pas assez de [!g*0] !",
                    ["t"] = "A",
                    ["i"] = 4,
                    ["links"] = new JArray(new JObject
                    {
                        ["to"] = "Star Coin", ["form"] = "f1", ["case"] = "lower-first", ["by"] = "H", ["was"] = "pièces d'étoile", ["own"] = "ces pièces",
                    }),
                },
                ["Play"] = new JObject { ["v"] = "Jouer", ["t"] = "A", ["i"] = 2 },
                ["Star Coin"] = new JObject
                {
                    ["v"] = "Pièce d'étoile",
                    ["t"] = "V",
                    ["i"] = 1,
                    ["term"] = true,
                    ["forms"] = new JObject { ["f2"] = "de la pièce d'étoile", ["f1"] = "pièces d'étoile" },
                    ["use"] = new JObject
                    {
                        ["t0a1b2c3d4e5"] = "f1",
                        ["t111111111111"] = new JObject { ["c0"] = "f1", ["c1"] = "f2" },
                        ["t222222222222"] = null,
                    },
                    ["class"] = new JObject { ["t111111111111"] = "c0" },
                },
                ["The key is stuck."] = new JObject
                {
                    ["v"] = "La touche est coincée.",
                    ["t"] = "H",
                    ["i"] = 5,
                    ["unlinked"] = new JArray(new JObject { ["to"] = "Key" }, new JObject { ["to"] = "Lock" }),
                },
                ["[!L*a][!L*b]"] = new JObject { ["v"] = "[!L*b] de [!L*a]", ["t"] = "A", ["i"] = 6, ["oracle"] = "accepted" },
                // A game text that starts with an underscore: a LINE, because its value holds a v.
                ["_Press"] = new JObject { ["v"] = "Appuyer", ["t"] = "H", ["i"] = 7 },
            };
            change?.Invoke(file);
            return file;
        }

        internal static string Text(JObject file) => file.ToString(Formatting.Indented);

        /// <summary>
        /// load → save, as the mod does it: the file read by LoadedFile (identity, what is not understood,
        /// lines), then written as PrepareSave and WriteSave write it.
        /// </summary>
        internal static string LoadThenSave(string fileText, bool backfillMissingIndices = false)
        {
            var parsed = JObject.Parse(fileText.Replace("\r\n", "\n"));
            var file = LoadedFile.Read(parsed);

            string folder = Path.Combine(Path.GetTempPath(), "ugt-f2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var store = new TranslationStore(Path.Combine(folder, "translations.json"));
                store.TakeIdentity(file);

                var read = file.Entries;
                if (backfillMissingIndices) read.AssignMissingIndices();

                var output = new JObject();
                output["_engine_version"] = 1;   // the stamp is of the CONTENT, set once the lines are known (below)
                output["_uuid"] = store.Uuid;
                if (file.SourceLanguage != null) output["_source_language"] = file.SourceLanguage;
                if (file.TargetLanguage != null) output["_target_language"] = file.TargetLanguage;
                store.WriteStampsInto(output);
                store.WriteOtherMetadataInto(output);

                // The snapshot PrepareSave takes, then the writer WriteSave calls.
                var lines = new Dictionary<string, TranslationEntry>();
                foreach (var kvp in read.Entries) lines[kvp.Key] = kvp.Value.Clone();
                TranslationFileEntries.WriteInto(output, lines);
                output["_engine_version"] = TranslationFormat.OfContent(store.HoldsGameLists,
                    lines.Values.Where(l => l.Fields != null).Select(l => l.ToLine()));
                return Text(output);
            }
            finally
            {
                try { Directory.Delete(folder, true); } catch (IOException) { /* a temp folder left behind proves nothing */ }
            }
        }

        // ── The checks ─────────────────────────────────────────────────────────────────────

        private static void TheFileComesOutAsItWentIn(Action<bool, string, string> check)
        {
            string text = Text(Format2File());
            string saved = LoadThenSave(text);
            check(saved == text,
                "a file of the format 2, loaded and saved, comes out byte for byte as it went in",
                "terms, forms, uses, classes, oracles, links and refusals, lists and a newer writer's names: "
                + "every line used to be rebuilt as {v, t, i} at the first save");

            var read = TranslationFileEntries.ReadAll(JObject.Parse(text));
            var star = read.Entries["Star Coin"];
            var sentence = read.Entries["Not enough Star Coins!"];
            check(read.Entries.Format == 2 && star.Fields != null && star.Fields.Term && star.Fields.Forms.Count == 2
                  && sentence.Fields != null && sentence.Fields.Links.Count == 1 && sentence.Fields.Links[0].To == "Star Coin"
                  && sentence.Value.Contains("[!g*0]") && read.Entries["Play"].Fields == null,
                "a line holds its fields after reading, a plain line holds none",
                "the marker stays in the words, the link is the line's own field");

            string twice = LoadThenSave(saved);
            check(twice == saved, "and a second round changes nothing", "a save must be a fixed point of a load");
        }

        private static void AFormat1FileIsUntouched(Action<bool, string, string> check)
        {
            var v1 = new JObject
            {
                ["_engine_version"] = 1,
                ["_uuid"] = "abc-123",
                ["_source_language"] = "en",
                ["_target_language"] = "fr",
                ["Hello"] = new JObject { ["v"] = "Bonjour", ["t"] = "H", ["i"] = 1 },
                ["Play"] = new JObject { ["v"] = "Jouer", ["t"] = "A", ["i"] = 2 },
                ["Quit"] = new JObject { ["v"] = "", ["t"] = "H", ["i"] = 3 },
                ["Skip"] = new JObject { ["v"] = "Skip", ["t"] = "S" },
            };
            string text = Text(v1);
            check(LoadThenSave(text) == text,
                "a file of the format 1 is written with exactly the bytes it had",
                "the new reader and writer must cost a v1 file nothing: same keys, same order, no field invented");

            var read = TranslationFileEntries.ReadAll(JObject.Parse(text));
            check(read.Entries.Format == 1 && read.Entries.Values.All(l => l.Fields == null),
                "no line of a v1 file holds a field object",
                "the path a text takes to the screen must not allocate for an ordinary line");

            // The ancestor of a v1 file is v and t only, as ever — no index, no new key.
            string folder = Path.Combine(Path.GetTempPath(), "ugt-f2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string path = Path.Combine(folder, "translations.json");
                var store = new TranslationStore(path);
                store.NoteSynced("h1", 5, read.Entries, null);
                var expected = new JObject();
                foreach (var kvp in new SortedDictionary<string, TranslationEntry>(read.Entries, StringComparer.Ordinal))
                    expected[kvp.Key] = new JObject { ["v"] = kvp.Value.Value, ["t"] = kvp.Value.Tag };
                // Written in the order the lines were handed over, as it always was.
                var inHandedOrder = new JObject();
                foreach (var kvp in read.Entries)
                    inHandedOrder[kvp.Key] = new JObject { ["v"] = kvp.Value.Value, ["t"] = kvp.Value.Tag };
                check(File.ReadAllText(store.AncestorPath) == inHandedOrder.ToString(Formatting.Indented),
                    "the ancestor of a v1 file is written as before: v and t, nothing else",
                    "an ancestor never carried the capture order, and its bytes are compared by nobody but the next merge");
            }
            finally
            {
                try { Directory.Delete(folder, true); } catch (IOException) { /* nothing proven */ }
            }
        }

        private static void ADownloadThenASave(Action<bool, string, string> check)
        {
            // A published file reaches the disk as it came, is read, then saved at once (the ancestor
            // moves and the file is written). The capture order of a line that has none is the one
            // change the mod makes.
            var downloaded = Format2File(f => ((JObject)f["Play"]).Remove("i"));
            var expected = Format2File(f => ((JObject)f["Play"])["i"] = 8);

            string saved = LoadThenSave(Text(downloaded), backfillMissingIndices: true);
            check(saved == Text(expected),
                "a download then a save changes the capture order of a line that had none, and nothing else",
                "the first save after a download is where every field used to be lost");
        }

        private static void WhatIsNotUnderstoodIsKept(Action<bool, string, string> check)
        {
            string text = Text(Format2File());
            var file = LoadedFile.Read(JObject.Parse(text));
            check(file.Unknown.Select(u => u.Key).SequenceEqual(new[] { "_lists", "_future_thing" }),
                "a name the mod does not act on is kept, in the order it came",
                "_lists is the socle's own name and the mod does not interpret it yet");
            check(file.Entries.Entries.ContainsKey("_Press") && !file.Entries.Entries.ContainsKey("_lists")
                  && !file.Entries.Entries.ContainsKey("_future_thing"),
                "an underscore name holding a v is a line, one holding none is metadata",
                "a game's text can begin with an underscore; the rule is the socle's (TranslationFileKeys), not a prefix");

            // Sent as well: what is not understood travels with the document the site receives.
            string folder = Path.Combine(Path.GetTempPath(), "ugt-f2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var store = new TranslationStore(Path.Combine(folder, "translations.json"));
                store.TakeIdentity(file);
                var document = new JObject { ["_uuid"] = "abc-123" };
                store.WriteOtherMetadataInto(document);
                check(document["_lists"] != null && JToken.DeepEquals(document["_lists"], JObject.Parse(text)["_lists"])
                      && document["_future_thing"] != null,
                    "the lists and a newer writer's names are in the document that is sent",
                    "a download re-uploaded without them would delete the extraction's lists for everybody");

                // What the mod writes itself is never overwritten by what was read.
                var withOwnUuid = new JObject { ["_lists"] = "mine" };
                store.WriteOtherMetadataInto(withOwnUuid);
                check((string)withOwnUuid["_lists"] == "mine",
                    "a name the mod writes itself is never overwritten from what was read",
                    "the kept names fill gaps, they do not decide");

                // The next file is its own: nothing of this one survives a load that has none.
                store.TakeIdentity(LoadedFile.Read(JObject.Parse(Text(new JObject { ["_uuid"] = "u2", ["A"] = new JObject { ["v"] = "a", ["t"] = "A" } }))));
                var empty = new JObject();
                store.WriteOtherMetadataInto(empty);
                check(!empty.HasValues, "a file with none does not inherit the previous file's",
                    "the fourth defect of the family (analyse/plan-prealables-couches.md 6r)");
            }
            finally
            {
                try { Directory.Delete(folder, true); } catch (IOException) { /* nothing proven */ }
            }
        }

        private static void TheAncestor(Action<bool, string, string> check)
        {
            var lines = TranslationFileEntries.ReadAll(Format2File()).Entries;
            string folder = Path.Combine(Path.GetTempPath(), "ugt-f2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string path = Path.Combine(folder, "translations.json");
                var store = new TranslationStore(path);
                store.NoteSynced("h1", 12, lines, null);

                var written = JObject.Parse(File.ReadAllText(store.AncestorPath));
                check(written["Star Coin"]["term"] != null && written["Not enough Star Coins!"]["links"] != null
                      && written["Play"]["i"] == null && written["Star Coin"]["i"] == null,
                    "an ancestor is written with the fields of its lines, and without a capture order",
                    "a merge that compares a line holding links to an ancestor that never held any sees a change that is not one");

                var again = new TranslationStore(path);
                again.LoadAncestor();
                check(again.Ancestor.Count == lines.Count
                      && lines.All(kvp => again.Ancestor.TryGetValue(kvp.Key, out var held) && TranslationEntry.Same(held, kvp.Value)),
                    "an ancestor of the format 2 is read back with its fields",
                    "the three-way merge reads the ancestor through this");
                check(LineSet.FormatOf(again.Ancestor) == 2, "and says it is of the format 2",
                    "a format 1 ancestor held no field; a format 2 one that holds none removed them");

                // The Main's ancestor goes through the same reader and writer.
                store.NoteMainMerged(lines, "mainhash", null);
                var main = new TranslationStore(path).ReadMainAncestor();
                check(main.Count == lines.Count && TranslationEntry.Same(main["Star Coin"], lines["Star Coin"]),
                    "the Main's ancestor keeps the fields as well", "a branch merges against it");
            }
            finally
            {
                try { Directory.Delete(folder, true); } catch (IOException) { /* nothing proven */ }
            }
        }

        private static void TheHashIsTheSocles(Action<bool, string, string> check)
        {
            string path = Find("common", "corpus", "rules", "sync.json");
            check(path != null, "the socle's hash vectors are found", "this check reads them; without them, it proves nothing");
            if (path == null) return;

            var doc = JObject.Parse(File.ReadAllText(path));
            int held = 0, skippedBare = 0;
            foreach (JObject c in (JArray)doc["cases"])
            {
                string id = (string)c["id"];
                if (!id.StartsWith("sync/content_hash/v2-", StringComparison.Ordinal)) continue;

                var input = (JObject)c["in"];
                var lines = (JObject)input["lines"];
                // The mod turns a pre-tag line into {v, t} in its cache, and hashes it so: the vector's
                // bare-string line is a case about the SITE reading a raw file, not about this.
                if (lines.Properties().Any(p => p.Value.Type == JTokenType.String)) { skippedBare++; continue; }
                held++;

                var entries = TranslationFileEntries.ReadAll(lines).Entries;
                string hash = LineHashing.ContentHash(entries, null, (string)input["uuid"]);
                check(hash == (string)c["out"], id + " — the mod's hash is the socle's",
                    "the mod hashed the words and the tag alone, so a file holding a field never matched the site's hash");
            }
            check(held >= 8, $"{held} vectors of the format 2 replayed ({skippedBare} with a pre-tag line left to the site)",
                "fewer than the socle holds: the file was mis-read");

            // The same lines hashed through the fields-less path (what the mod did) differ — the vector is not decoration.
            var star = TranslationFileEntries.ReadAll(Format2File()).Entries;
            var plain = new Dictionary<string, TranslationEntry>();
            foreach (var kvp in star) plain[kvp.Key] = new TranslationEntry { Value = kvp.Value.Value, Tag = kvp.Value.Tag };
            check(LineHashing.ContentHash(star, null, "u") != LineHashing.ContentHash(plain, null, "u"),
                "a line's fields are part of what is hashed",
                "two translations that differ by a link are two translations");
        }

        private static void TheCountOfChanges(Action<bool, string, string> check)
        {
            string folder = Path.Combine(Path.GetTempPath(), "ugt-f2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var store = new TranslationStore(Path.Combine(folder, "translations.json"));
                var lines = TranslationFileEntries.ReadAll(Format2File()).Entries;
                store.NoteSynced("h1", 12, lines, null);

                var now = LineSet.Copy(lines, keepIndex: true, format: 2);
                check(store.Recount(now) == 0, "the same lines count no change", "the count is what decides « nothing to send »");

                var sentence = now["Not enough Star Coins!"];
                var links = sentence.Fields.Links.ToList();
                var moved = links[0];
                moved.Form = "f2";
                links[0] = moved;
                sentence.Fields = sentence.Fields.WithLinks(links);
                check(store.Recount(now) == 1,
                    "a link moved to another form is a change to send",
                    "the count compared the words and the tag, so a link added or moved was « nothing to upload »");

                var edited = now["Play"];
                check(store.Recount(now) == 1, "an ordinary line, untouched, still counts nothing", "no false change");
                store.NoteLocalEdit("Play", new TranslationEntry { Value = "Lancer", Tag = "H" });
                int running = store.LocalChanges;
                check(running == 2, "the running figure counts a line edited after the sync",
                    "between two writes the screens read this one");
                var same = sentence.Clone();
                store.NoteLocalEdit("Star Coin", lines["Star Coin"].Clone());
                check(store.LocalChanges == running, "an edit that leaves a line as it was counts nothing", "same words, same fields");

                // A refusal added to the line.
                var star = now["Star Coin"];
                star.Fields = star.Fields.WithUnlinked(new[] { "Coin" });
                check(store.Recount(now) == 2, "a refused entry is a change too", "a person's refusal is work");
            }
            finally
            {
                try { Directory.Delete(folder, true); } catch (IOException) { /* nothing proven */ }
            }
        }

        private static void WhenALineIsCopied(Action<bool, string, string> check)
        {
            var original = TranslationFileEntries.ReadAll(Format2File()).Entries["Star Coin"];
            var copy = original.Clone();
            check(copy != original && TranslationEntry.Same(copy, original) && copy.Index == original.Index
                  && ReferenceEquals(copy.Fields, original.Fields),
                "a copy of a line holds the same fields (shared: they are never edited in place)",
                "a retranslation that fails puts the line back from such a copy");

            var ancestorCopy = original.Clone(keepIndex: false);
            check(ancestorCopy.Index == null && ancestorCopy.Fields != null, "a copy for the ancestor drops the capture order only",
                "an ancestor never carried it");

            copy.Fields = copy.Fields.WithLinks(new[] { new LineLink { To = "x", By = "A", Was = "y" } });
            check(original.Fields.Links == null, "changing the copy's fields does not change the line",
                "a snapshot taken before an edit must never see it");

            // The line taken out by a retranslation and put back after an answer that failed.
            var taken = original.Clone();
            var restored = taken.Clone();
            check(restored.Value == original.Value && restored.Tag == original.Tag
                  && TranslationEntry.Same(restored, original),
                "a line restored after a retranslation that failed is the line it was",
                "words, tag, capture order and fields — never a part");
        }

        private static void WhenAFieldIsMalformed(Action<bool, string, string> check)
        {
            string[] bad =
            {
                @"{""v"":""a"",""t"":""A"",""term"":""yes""}",
                @"{""v"":""a"",""t"":""A"",""forms"":[""x""]}",
                @"{""v"":""a"",""t"":""A"",""forms"":{""f1"":3}}",
                @"{""v"":""a"",""t"":""A"",""links"":{""to"":""x""}}",
                @"{""v"":""a"",""t"":""A"",""links"":[""x""]}",
                @"{""v"":""a"",""t"":""A"",""unlinked"":[""Key""]}",
                @"{""v"":""a"",""t"":""A"",""oracle"":4}",
                @"{""v"":""a"",""t"":""A"",""use"":{""t1"":3}}",
            };
            foreach (var line in bad)
            {
                bool threw = false;
                try { TranslationFileEntries.ReadLine(JToken.Parse(line), true, out _); }
                catch (FormatException) { threw = true; }
                check(threw, "a field of the wrong shape is refused, not dropped: " + line,
                    "the loader sets such a file aside; a reader that drops the field would write the file back without it");
            }
        }

        private static void TheStampIsOfTheContent(Action<bool, string, string> check)
        {
            // A file of the format 1 is stamped 1 whatever this mod speaks; one holding a field or the game's lists, 2.
            var v1 = Text(new JObject { ["_engine_version"] = 1, ["_uuid"] = "u", ["Play"] = new JObject { ["v"] = "Jouer", ["t"] = "A" } });
            check(JObject.Parse(LoadThenSave(v1))["_engine_version"].Value<int>() == 1,
                "a file with no field of the format 2 is stamped 1", "stamping what the mod speaks would close every v1 file to older mods for nothing");

            var withMarkerOnly = Text(new JObject { ["_engine_version"] = 1, ["_uuid"] = "u",
                ["Press [!g*0]"] = new JObject { ["v"] = "Touche [!g*0]", ["t"] = "A" } });
            check(JObject.Parse(LoadThenSave(withMarkerOnly))["_engine_version"].Value<int>() == 1,
                "a marker in the text with no link is the game's own text: still 1", "the marker is no evidence");

            var withLists = Text(new JObject { ["_engine_version"] = 2, ["_uuid"] = "u", ["_lists"] = new JObject { ["a"] = new JObject() },
                ["Play"] = new JObject { ["v"] = "Jouer", ["t"] = "A" } });
            check(JObject.Parse(LoadThenSave(withLists))["_engine_version"].Value<int>() == 2,
                "a file holding the game's lists is stamped 2", "the lists are of the format 2");

            check(JObject.Parse(LoadThenSave(Text(Format2File())))["_engine_version"].Value<int>() == 2,
                "a file holding a field is stamped 2", "the fixture holds all of them");

            var lostItsLast = Format2File(f => { f.Remove("_lists"); f.Remove("_future_thing"); foreach (var p in f.Properties().ToList()) if (p.Value is JObject o) foreach (var k in new[] { "term", "forms", "use", "class", "oracle", "links", "unlinked" }) o.Remove(k); });
            check(JObject.Parse(LoadThenSave(Text(lostItsLast)))["_engine_version"].Value<int>() == 1,
                "a file that loses its last field of the format 2 is a file of the format 1 again", "the stamp follows the content, both ways");

            string core = Find("UnityGameTranslator.Core", "TranslatorCore.cs");
            check(core != null && File.ReadAllText(core).Contains("TranslationFormat.OfContent(Store.HoldsGameLists"),
                "the mod's own save stamps by content", "TranslatorCore is not linked here: its source is read");
        }

        private static void LineEndingsAreTheSocles(Action<bool, string, string> check)
        {
            check(TextNormalization.NormalizeLineEndings("a\r\nb\rc\nd") == LineEndings.ToLf("a\r\nb\rc\nd")
                  && TextNormalization.NormalizeLineEndings(null) == null && TextNormalization.NormalizeLineEndings("") == "",
                "the mod's line-ending rule is the socle's", "written once");

            var line = TranslationFileEntries.ReadLine(JToken.Parse(
                "{\"v\":\"a\",\"t\":\"A\",\"forms\":{\"f1\":\"x\\r\\ny\"},\"links\":[{\"to\":\"K\\r\\nk\",\"by\":\"A\",\"was\":\"w\\rz\",\"own\":\"o\\r\\np\"}],\"unlinked\":[{\"to\":\"U\\r\\nu\"}]}"), true, out _);
            var fields = line.Fields;
            check(fields.Forms[0].Value == "x\ny" && fields.Links[0].To == "K\nk" && fields.Links[0].Was == "w\nz"
                  && fields.Links[0].Own == "o\np" && fields.Unlinked[0] == "U\nu",
                "every text of a line reads with LF alone, the format 2's included", "a CR kept in a link's words is a second hash for one text");
        }

        private static void WhenAFileIsMergedWithItself(Action<bool, string, string> check)
        {
            string text = Text(Format2File());
            var local = TranslationFileEntries.ReadAll(JObject.Parse(text)).Entries;
            var remote = TranslationFileEntries.ReadAll(JObject.Parse(text)).Entries;
            var ancestor = TranslationFileEntries.ReadAll(JObject.Parse(text)).Entries;

            var result = TranslationMerger.MergeWithTags(local, remote, ancestor);
            check(result.Conflicts.Count == 0 && result.Merged.Count == local.Count
                  && result.Statistics.UnchangedCount == local.Count,
                "a file merged with itself changes nothing and asks nothing",
                "every line is unchanged, fields included");

            var output = new JObject { ["_uuid"] = "abc-123" };
            TranslationFileEntries.WriteInto(output, result.Merged);
            var expected = new JObject { ["_uuid"] = "abc-123" };
            TranslationFileEntries.WriteInto(expected, local);
            check(Text(output) == Text(expected) && result.Merged["Star Coin"].Fields != null,
                "and the merged lines write the same fields", "what a merge returns is what the file is saved from");

            // The same file, hand-built, merged with a copy: the fields are the same, but no longer the same objects.
            var remoteCopy = LineSet.Copy(local, true, 2);
            var viaCopy = TranslationMerger.MergeWithTags(local, remoteCopy, LineSet.Copy(local, false, 2));
            check(viaCopy.Conflicts.Count == 0 && viaCopy.Statistics.UnchangedCount == local.Count,
                "the same holds for copies, not only for the same objects", "comparison is by content");
        }

        private static TranslationEntry Line(string value, string tag, long? index = null, LineFields fields = null)
            => new TranslationEntry { Value = value, Tag = tag, Index = index, Fields = fields };

        private static LineFields Links(params LineLink[] links)
            => new LineFields(false, null, null, null, null, links, null);

        private static LineLink Link(string by, string form = "f1", string was = "pièces")
            => new LineLink { To = "Star Coin", Form = form, By = by, Was = was };

        private static void WhenTheSocleSettlesAFieldsOfALine(Action<bool, string, string> check)
        {
            // 1. A remote file of the format 1 takes the words; the local line keeps its fields.
            var local = new Dictionary<string, TranslationEntry>
            {
                ["Play"] = Line("Jouer", "A", 1, new LineFields(true, new[] { new KeyValuePair<string, string>("f1", "jouons") }, null, null, null, null, null)),
            };
            var remote = new Dictionary<string, TranslationEntry> { ["Play"] = Line("Lancer", "H", 1) };
            var ancestor = new Dictionary<string, TranslationEntry> { ["Play"] = Line("Jouer", "A") };
            var plain = TranslationMerger.MergeWithTags(local, remote, ancestor, 2, 1, 1);
            check(plain.Conflicts.Count == 0 && plain.Merged["Play"].Value == "Lancer"
                  && plain.Merged["Play"].Fields != null && plain.Merged["Play"].Fields.Term,
                "taking a human's words from a file of the format 1 keeps the term mark and the forms of the line",
                "a branch written before the Main grew its marks must not erase one by not having it");
            check(!ReferenceEquals(plain.Merged["Play"], remote["Play"]) && remote["Play"].Fields == null,
                "the line built is a copy; the side it came from is not touched", "the caller's instances stay theirs");

            // 1b. A plain local dictionary of the format 1 (no field in it) against a remote file of the format 2: what the local side lacks it never
            // removed, whatever format this mod reads — the remote line keeps its mark and its forms.
            var plainLocal = new Dictionary<string, TranslationEntry> { ["Play"] = Line("Jouer", "A", 1) };
            var markedRemote = new Dictionary<string, TranslationEntry>
            {
                ["Play"] = Line("Jouer", "A", 1, new LineFields(true, new[] { new KeyValuePair<string, string>("f1", "jouons") }, null, null, null, null, null)),
            };
            var keptMark = TranslationMerger.MergeWithTags(plainLocal, markedRemote, new Dictionary<string, TranslationEntry> { ["Play"] = markedRemote["Play"] });
            check(keptMark.Merged["Play"].Fields != null && keptMark.Merged["Play"].Fields.Term && keptMark.Merged["Play"].Fields.Forms.Count == 1,
                "a local file of the format 1 merged with a remote of the format 2 does not remove the remote's marks (the ancestor holding them)",
                "the local format is what the file holds (none: the format 1), never what this mod reads");

            // 2. The machine rewrites the words of a sentence a person had linked: not its call.
            var sentenceKey = "Not enough Star Coins!";
            var personal = Line("Pas assez de [!g*0] !", "A", 4, Links(Link("H")));
            var rewritten = Line("Pas assez de pièces !", "A", 4);
            var lost = TranslationMerger.MergeWithTags(
                new Dictionary<string, TranslationEntry> { [sentenceKey] = personal },
                new Dictionary<string, TranslationEntry> { [sentenceKey] = rewritten },
                new Dictionary<string, TranslationEntry> { [sentenceKey] = personal.Clone() }, 2, 2, 2);
            check(lost.Conflicts.Count == 1 && lost.Conflicts[0].Type == ConflictType.PersonDecisionLost
                  && lost.Conflicts[0].Suggested == MergeVerdict.TakeLocal
                  && ReferenceEquals(lost.Merged[sentenceKey], personal),
                "a machine rewriting a sentence a person linked is a conflict, and the person's line is the one shown",
                "the machine never replaces a person's decision; somebody decides");

            // 3. Refusals of both sides are merged element by element, and the line stays the local side's.
            var mine = Line("La touche", "H", 5, new LineFields(false, null, null, null, null, null, new[] { "Key" }));
            var theirs = Line("La touche", "A", 5, new LineFields(false, null, null, null, null, null, new[] { "Lock" }));
            var both = TranslationMerger.MergeWithTags(
                new Dictionary<string, TranslationEntry> { ["Stuck"] = mine, ["Other"] = Line("Autre", "A", 6) },
                new Dictionary<string, TranslationEntry> { ["Stuck"] = theirs, ["New"] = Line("Neuf", "A", 5) },
                new Dictionary<string, TranslationEntry> { ["Stuck"] = Line("La touche", "A", 5), ["Other"] = Line("Autre", "A", 6) },
                2, 2, 2);
            check(both.Merged["Stuck"].Value == "La touche" && both.Merged["Stuck"].Tag == "H"
                  && both.Merged["Stuck"].Fields.Unlinked.SequenceEqual(new[] { "Key", "Lock" }),
                "refusals added on both sides are both kept",
                "a person's refusal is never lost because the other side won the line");
            check(!ReferenceEquals(both.Merged["Stuck"], mine) && mine.Fields.Unlinked.Count == 1,
                "the merged line is built; the local line is not edited", "a snapshot of the cache must not move under it");
            check(both.Merged["Stuck"].Index == 5 && both.Merged["New"].Index != 5,
                "a line built from a local one is still the local side's when capture orders collide",
                "the renumbering tells local from remote by identity; a rebuilt line must be counted with its side");

            // 4. A person's link kept over a machine's, link by link.
            var human = Line("Pas assez de [!g*0] !", "V", 4, Links(Link("H", "f2")));
            var machine = Line("Pas assez de [!g*0] !", "V", 4, Links(Link("A", "f1")));
            var linkMerge = TranslationMerger.MergeWithTags(
                new Dictionary<string, TranslationEntry> { [sentenceKey] = machine },
                new Dictionary<string, TranslationEntry> { [sentenceKey] = human },
                new Dictionary<string, TranslationEntry> { [sentenceKey] = Line("Pas assez de [!g*0] !", "V", 4, Links(Link("A", "f0"))) },
                2, 2, 2);
            var winner = linkMerge.Merged[sentenceKey];
            check(winner.Fields.Links.Count == 1 && winner.Fields.Links[0].By == "H" && winner.Fields.Links[0].Form == "f2",
                "of two links moved on both sides, the one a person set stands", "the machine never replaces a person's decision");

            // 5. Links are only for the words they were written for.
            var oldWords = Line("Pas assez de [!g*0] !", "A", 4, Links(Link("A")));
            var newWords = Line("Plus de pièces.", "H", 4);
            var dropped = TranslationMerger.MergeWithTags(
                new Dictionary<string, TranslationEntry> { [sentenceKey] = oldWords },
                new Dictionary<string, TranslationEntry> { [sentenceKey] = newWords },
                new Dictionary<string, TranslationEntry> { [sentenceKey] = Line("Pas assez de [!g*0] !", "A") }, 2, 1, 1);
            check(dropped.Merged[sentenceKey].Value == "Plus de pièces." && dropped.Merged[sentenceKey].Fields == null,
                "the links of words that are gone do not follow the new words",
                "a marker with no link, or a link with no marker, is a hole in the sentence");

            check(ConflictTypeIsTranslated(), "every kind of conflict the socle has reaches the panel as one of its own",
                "a fifth kind falling into « both modified » would be told wrongly");
        }

        private static bool ConflictTypeIsTranslated()
        {
            foreach (ConflictKind kind in Enum.GetValues(typeof(ConflictKind)))
                if (!Enum.IsDefined(typeof(ConflictType), kind.ToString())) return false;
            return true;
        }

        private static void TheKeptHash(Action<bool, string, string> check)
        {
            var lines = TranslationFileEntries.ReadAll(Format2File()).Entries;
            var ancestor = new LineSet();
            var kept = new KeptHash();
            int computed = 0;
            string Hash() { computed++; return LineHashing.ContentHash(lines, ancestor, "u"); }

            string first = kept.Of(lines, lines.Count, ancestor, "u", Hash);
            var sentence = lines["Not enough Star Coins!"];
            sentence.Fields = sentence.Fields.WithLinks(new[] { Link("H") });

            check(kept.Of(lines, lines.Count, ancestor, "u", Hash) == first && computed == 1,
                "a field changed in place and NOT said leaves the kept hash as it was",
                "this is the hole every door that edits a field must close with ContentChanged");
            kept.Changed();
            string after = kept.Of(lines, lines.Count, ancestor, "u", Hash);
            check(after != first && computed == 2,
                "a field changed in place and said is hashed again, and the hash moved",
                "a hash kept too long is « up to date » said over unpublished changes");
        }

        private static string Find(params string[] parts)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var segments = new List<string> { dir.FullName };
                segments.AddRange(parts);
                string candidate = Path.Combine(segments.ToArray());
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            return null;
        }
    }
}
