using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// The translation's own history on this machine: copies taken by an action, and copies taken
    /// because somebody asked.
    ///
    /// 🔴 **It lives in the mod because the mod is the only product always present.** Somebody may
    /// never install the Manager — that is the case for everyone today — and a safety net that
    /// only exists in a tool they do not have is not a safety net. The Manager reads and writes
    /// these very folders; it adds comfort, never capability.
    ///
    /// ⚠ **What is decided lives in <see cref="Backups"/>** (the shared library): the folder, the
    /// two families, their limits, which assets belong to a copy, and every word a row reads. This
    /// file does the reading and writing, because the two products disagree about their JSON and
    /// the shared library is deliberately dependency-free.
    ///
    /// ⚠ **Nothing here ever throws into the game.** A copy that cannot be written must not stop
    /// the act the player asked for — it is reported in the log and the act continues. Losing a
    /// safety copy is bad; losing the operation it was protecting is worse.
    /// </summary>
    public static class TranslationBackups
    {
        /// <summary>The folder holding every copy, inside this game's mod folder.</summary>
        public static string Folder =>
            string.IsNullOrEmpty(TranslatorCore.ModFolder)
                ? null
                : Path.Combine(TranslatorCore.ModFolder, Backups.FolderName);

        // The names as a copy stores them — the same the game folder uses, so a copy IS the folder.
        private const string TranslationFile = TranslationFiles.Name;
        private static readonly string AncestorFile = TranslationFiles.AncestorOf(TranslationFiles.Name);

        /// <summary>Marks an id naming a file an earlier version left, rather than a folder.</summary>
        private const string LegacyPrefix = "legacy:";

        // ── Reading ───────────────────────────────────────────────────────

        /// <summary>
        /// Every copy this game holds, newest first.
        ///
        /// ⚠ Read from each copy's own `about.json` and never by opening the translation beside
        /// it: fifteen files of half a megabyte, parsed to draw a list, is a list that takes a
        /// second to appear in a game.
        /// </summary>
        public static List<BackupEntry> List()
        {
            var entries = new List<BackupEntry>();

            try
            {
                var root = Folder;

                // ⚠ Not an early return. Every install that exists today has no backups folder and
                // several older copies beside the translation; leaving at the first line would
                // have shown "nothing kept" to exactly the people who have the most to lose.
                if (root != null && Directory.Exists(root))
                {
                    foreach (var directory in Directory.GetDirectories(root))
                    {
                        var name = Path.GetFileName(directory);
                        if (!Backups.IsBackupFolder(name, out var saved)) continue;

                        // A folder with no translation in it is not a copy of anything. It happens
                        // when a write was interrupted, and offering it would promise a restore
                        // that puts nothing back.
                        if (!File.Exists(Path.Combine(directory, TranslationFile))) continue;

                        entries.Add(ReadAbout(directory, name, saved));
                    }
                }

                entries.AddRange(Legacy());
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not list copies: {e.Message}");
            }

            entries.Sort((a, b) => b.At.CompareTo(a.At));
            return entries;
        }

        /// <summary>
        /// What earlier versions left beside the translation: the single `.backup` this mod used
        /// to overwrite, the orphaned `.prepurge`, and the folder the Manager filled.
        ///
        /// 🔴 **Listed, not ignored.** Each of them is somebody's translation. And the Manager
        /// lists them, so a mod that did not would show "nothing kept" over the same folder the
        /// tool describes as holding four copies — two windows disagreeing about one disk.
        ///
        /// ⚠ Nothing new is written in those shapes, and they rotate with the automatic copies they
        /// stand for (see the rotation) — Keep moves one into a proper folder.
        /// </summary>
        private static List<BackupEntry> Legacy()
        {
            var found = new List<BackupEntry>();

            void Add(string path)
            {
                try
                {
                    found.Add(new BackupEntry
                    {
                        Id = LegacyPrefix + Path.GetFileName(path),
                        At = File.GetLastWriteTime(path),
                        Reason = BackupReason.Unknown,
                        Lines = CountLines(path),
                        Uuid = UuidIn(path),
                        WithAssets = false,
                    });
                }
                catch (Exception e)
                {
                    TranslatorCore.LogWarning($"[Backups] Skipped {path}: {e.Message}");
                }
            }

            try
            {
                var folder = TranslatorCore.ModFolder;
                if (string.IsNullOrEmpty(folder)) return found;

                foreach (var loose in new[] { ".backup", ".prepurge" })
                {
                    var file = TranslatorCore.CachePath + loose;
                    if (File.Exists(file)) Add(file);
                }

                var removed = Path.Combine(folder, "removed");
                if (Directory.Exists(removed))
                {
                    foreach (var file in Directory.GetFiles(removed, "translations-*.json"))
                        Add(file);
                }
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not read older copies: {e.Message}");
            }

            return found;
        }

        /// <summary>
        /// The file behind a legacy id, or null when the id names one of our own folders.
        ///
        /// ⚠ The name only, never a path: an id is data read off a disk, and one walking up with
        /// ".." would have a restore reach outside the folder it belongs to.
        /// </summary>
        private static string LegacyPath(string id)
        {
            if (id == null || !id.StartsWith(LegacyPrefix, StringComparison.Ordinal)) return null;

            var name = Path.GetFileName(id.Substring(LegacyPrefix.Length));
            if (string.IsNullOrEmpty(name)) return null;

            // The two loose ones sit beside the translation; the dated ones in `removed/`.
            var beside = Path.Combine(TranslatorCore.ModFolder, name);
            if (File.Exists(beside)) return beside;

            var removed = Path.Combine(TranslatorCore.ModFolder, "removed", name);
            return File.Exists(removed) ? removed : null;
        }

        private static int CountLines(string path)
        {
            try
            {
                var root = JObject.Parse(File.ReadAllText(path));
                var count = 0;

                foreach (var property in root.Properties())
                {
                    if (TranslationFileEntries.IsLine(property.Name, property.Value)) count++;
                }

                return count;
            }
            // A backup file somebody edited or a copy cut short: its row shows 0 lines, and it is said.
            catch (Exception ex)
            {
                Faults.Say("TranslationBackups.CountLines", ex, Path.GetFileName(path));
                return 0;
            }
        }

        private static string UuidIn(string path)
        {
            try
            {
                return JObject.Parse(File.ReadAllText(path))["_uuid"]?.Value<string>();
            }
            catch (Exception ex)
            {
                Faults.Say("TranslationBackups.UuidIn", ex, Path.GetFileName(path));
                return null;
            }
        }

        /// <summary>
        /// Reads what a copy translates out of the copy itself, and writes it into its description
        /// so nobody has to look again.
        ///
        /// ⚠ Silent on failure, on purpose: this fills in a decoration. A copy whose file cannot be
        /// read is still restorable, and that is what the row is for — the same reasoning as the
        /// unreadable description above. What it must NOT do is come back next time, which is why
        /// the mark is written even when nothing was found.
        /// </summary>
        private static void LearnLanguages(string directory, string aboutPath, JObject about,
                                           BackupEntry entry)
        {
            try
            {
                var file = Path.Combine(directory, TranslationFile);
                if (File.Exists(file))
                {
                    var saved = JObject.Parse(File.ReadAllText(file));
                    entry.SourceLanguage = saved["_source_language"]?.Value<string>();
                    entry.TargetLanguage = saved["_target_language"]?.Value<string>();
                }

                entry.LanguagesKnown = true;

                about["languages"] = true;
                about["source_language"] = entry.SourceLanguage;
                about["target_language"] = entry.TargetLanguage;

                File.WriteAllText(aboutPath, about.ToString(Newtonsoft.Json.Formatting.Indented));
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not read the languages of a copy: {e.Message}");
            }
        }

        private static BackupEntry ReadAbout(string directory, string id, bool saved)
        {
            var entry = new BackupEntry
            {
                Id = id,
                Reason = saved ? BackupReason.Saved : BackupReason.Unknown,
                WithAssets = saved,

                // ⚠ The folder name is the first answer and a reliable one: only Keep and the
                // Backup button ever produce a `saved-` folder.
                Kept = saved,
            };

            // ⚠ The folder name is the fallback for the date, and it is a good one: it was written
            // by us, in a sortable form, and it survives a copy of the folder — which a file
            // timestamp does not.
            entry.At = StampOf(id);

            try
            {
                var about = Path.Combine(directory, Backups.AboutFileName);
                if (!File.Exists(about)) return entry;

                var json = JObject.Parse(File.ReadAllText(about));

                if (json["at"]?.Value<string>() is string at
                    && DateTime.TryParse(at, System.Globalization.CultureInfo.InvariantCulture,
                                         System.Globalization.DateTimeStyles.None, out var parsed))
                {
                    entry.At = parsed;
                }

                if (json["reason"]?.Value<string>() is string reason
                    && Enum.TryParse(reason, ignoreCase: true, out BackupReason known))
                {
                    entry.Reason = known;
                }

                // ⚠ Read, and never un-set: the reason above has just overwritten what the folder
                // name said, and rebuilding "is it kept" from it is the defect this line answers.
                if (json["kept"]?.Value<bool>() == true) entry.Kept = true;

                entry.By = json["by"]?.Value<string>();
                entry.Label = json["label"]?.Value<string>();
                entry.Lines = json["lines"]?.Value<int>() ?? 0;
                entry.ByHand = json["by_hand"]?.Value<int>() ?? 0;
                entry.Uuid = json["uuid"]?.Value<string>();
                entry.WithAssets = json["assets"]?.Value<bool>() ?? saved;

                entry.LanguagesKnown = json["languages"]?.Value<bool>() ?? false;
                entry.SourceLanguage = json["source_language"]?.Value<string>();
                entry.TargetLanguage = json["target_language"]?.Value<string>();

                // 🔴 **Asked once, of a copy taken before descriptions carried this.** The languages
                // are in the saved translation, not in the note beside it, so every older backup has
                // them on disk and not here. Reading them on every draw would be a file opened per
                // row; leaving them blank for ever would have the screen say two different things
                // about two identical copies.
                //
                // ⚠ The answer is written back whatever it is — see the note on LanguagesKnown. A
                // translation that names no language is a valid answer, and must not send us back
                // to the file on the next draw.
                if (!entry.LanguagesKnown) LearnLanguages(directory, about, json, entry);
            }
            catch (Exception e)
            {
                // A description we cannot read costs the row its details, never its existence:
                // the translation beside it is still restorable, and that is what matters.
                TranslatorCore.LogWarning($"[Backups] Unreadable description in {id}: {e.Message}");
            }

            return entry;
        }

        private static DateTime StampOf(string id)
        {
            var dash = id.IndexOf('-');
            if (dash >= 0
                && DateTime.TryParseExact(id.Substring(dash + 1), "yyyyMMdd-HHmmss",
                                          System.Globalization.CultureInfo.InvariantCulture,
                                          System.Globalization.DateTimeStyles.None, out var at))
            {
                return at;
            }

            return DateTime.MinValue;
        }

        // ── Taking a copy ─────────────────────────────────────────────────

        /// <summary>
        /// The copy an ACTION takes, before something replaces the translation wholesale.
        ///
        /// 🔴 Called from inside the replacement itself, never beside it — see
        /// <see cref="TranslatorCore.ReplaceTranslationFile"/>. A path added later that writes the
        /// file without asking anybody is exactly how this was found missing once already.
        /// </summary>
        /// <param name="by">Whose translation the act involves, as a mention. Optional.</param>
        /// <param name="withAssets">
        /// ⚠ False everywhere but one caller: an ordinary replacement leaves fonts and images where they
        /// are. Adding an asset pack is the exception — it may replace a picture somebody retouched by
        /// hand, which exists nowhere else (the same rule as UGT Manager's TakeAutomatic).
        /// </param>
        public static void TakeAutomatic(BackupReason reason, string by = null, bool withAssets = false)
        {
            if (reason == BackupReason.Saved)
            {
                TranslatorCore.LogWarning("[Backups] TakeAutomatic asked for a saved copy — ignored");
                return;
            }

            Take(reason, by, label: null, withAssets: withAssets);
            Prune();
        }

        /// <summary>
        /// The copy somebody asks for. Carries the fonts and images the translation names.
        ///
        /// ⚠ No name is asked for here. Somebody taking a safety copy before a risky move must not
        /// be stopped by a text field — in a game, least of all. The row is renamed afterwards.
        /// </summary>
        /// <returns>The new copy's id, or null when it could not be taken.</returns>
        public static string SaveCopy()
        {
            // ⚠ Both refusals, from the socle, on the figure the panel shows — so the button's
            // greyed state, the words in its tooltip and what happens when it is pressed anyway
            // can never disagree. The slot ceiling was checked here and the empty translation
            // nowhere, so a game with no lines took a backup that restores to nothing.
            var why = Backups.WhyCannotSave(List(), TranslatorCore.TranslationCache?.Count ?? 0);
            if (why != null)
            {
                TranslatorCore.LogWarning($"[Backups] Refused: {why}");
                return null;
            }

            return Take(BackupReason.Saved, by: null, label: null, withAssets: true);
        }

        private static string Take(BackupReason reason, string by, string label, bool withAssets)
        {
            try
            {
                var root = Folder;
                if (root == null) return null;

                var source = TranslatorCore.CachePath;
                if (string.IsNullOrEmpty(source) || !File.Exists(source))
                {
                    // Nothing to copy is not a failure: a game whose translation has never been
                    // written has no history to keep.
                    return null;
                }

                // 🔴 **An empty one is not a failure either, and it is worse than nothing.** Here
                // rather than in SaveCopy alone, because the automatic family is where it does the
                // damage: five empty backups rotate the real ones out, and the act that caused each
                // of them was the act somebody wanted protecting. The figure is the cache, which is
                // what SaveCache is about to write into the file this copies.
                if (!Backups.HasAnythingToBackUp(TranslatorCore.TranslationCache?.Count ?? 0))
                {
                    return null;
                }

                // ⚠ Written to disk first. The cache in memory may hold lines this file does not,
                // and a copy of "what the player has" must be the file the player has — the same
                // thing a restore will put back.
                TranslatorCore.SaveCache();

                var id = UniqueId(root, reason);
                var directory = Path.Combine(root, id);
                Directory.CreateDirectory(directory);

                File.Copy(source, Path.Combine(directory, TranslationFile), overwrite: true);

                // 🔴 The ancestor travels with the translation, always. It describes the version
                // both sides agreed on; restoring a file while leaving the newer ancestor behind
                // leaves the next merge comparing against a state that never existed, and nothing
                // would ever notice.
                var ancestor = TranslationFiles.AncestorOf(source);
                if (File.Exists(ancestor))
                    File.Copy(ancestor, Path.Combine(directory, AncestorFile), overwrite: true);

                if (withAssets) CopyAssets(directory);

                WriteAbout(directory, reason, by, label, withAssets);

                TranslatorCore.LogInfo($"[Backups] Kept {id} ({Backups.Describe(reason, by)})");
                return id;
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not keep a copy: {e.Message}");
                return null;
            }
        }

        /// <summary>
        /// Two copies inside one second would collide on the name. Rare, and cheap to rule out.
        /// </summary>
        private static string UniqueId(string root, BackupReason reason)
        {
            var at = DateTime.Now;
            var id = Backups.NewId(reason, at);

            var attempt = 1;
            while (Directory.Exists(Path.Combine(root, id)) && attempt < 60)
            {
                at = at.AddSeconds(1);
                id = Backups.NewId(reason, at);
                attempt++;
            }

            return id;
        }

        /// <summary>
        /// Duplicate one backup folder, assets included.
        ///
        /// ⚠ Recursive because a copy can carry `fonts/` and `images/`. A flat copy would produce a
        /// saved backup that restores the lines and silently drops the fonts they were written for.
        /// </summary>
        private static void CopyFolder(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);

            foreach (var folder in Directory.GetDirectories(source))
                CopyFolder(folder, Path.Combine(destination, new DirectoryInfo(folder).Name));
        }

        private static void CopyAssets(string directory)
        {
            var wanted = Backups.AssetsToCopy(ImagesInUse(), FontsInUse());

            foreach (var relative in wanted)
            {
                try
                {
                    var source = Path.Combine(TranslatorCore.ModFolder,
                                              relative.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(source)) continue;

                    var target = Path.Combine(directory,
                                              relative.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.Copy(source, target, overwrite: true);
                }
                catch (Exception e)
                {
                    // One asset that cannot be copied costs that asset, never the copy: the
                    // translation itself is the thing that exists nowhere else.
                    TranslatorCore.LogWarning($"[Backups] Skipped {relative}: {e.Message}");
                }
            }
        }

        /// <summary>
        /// The image files this translation puts in place, read from the file itself.
        ///
        /// ⚠ Read under the key the file WRITES (<see cref="TranslationFiles.ImagesSection"/>). This
        /// read `_images` for weeks — a key nothing writes — so every saved copy carried the fonts
        /// and never an image, and nothing said so. The reading is <see cref="CompanionFiles"/>'s,
        /// where a check breaks it on purpose.
        /// </summary>
        private static List<string> ImagesInUse()
        {
            try
            {
                var path = TranslatorCore.CachePath;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return new List<string>();

                return CompanionFiles.ImagesNamedBy(JObject.Parse(File.ReadAllText(path)));
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not read the images in use: {e.Message}");
                return new List<string>();
            }
        }

        /// <summary>
        /// The font SOURCE files this game holds — the .ttf somebody dropped in.
        ///
        /// ⚠ Generated atlases are deliberately left out: they are rebuilt from the font beside
        /// them, and they are the largest thing in that folder. Keeping them would multiply the
        /// size of every copy for something nobody can lose.
        /// </summary>
        private static List<string> FontsInUse()
        {
            var names = new List<string>();

            try
            {
                var folder = Path.Combine(TranslatorCore.ModFolder, AssetPacks.FontsFolder);
                if (!Directory.Exists(folder)) return names;

                // Which files are font sources is the socle's answer, shared with the Manager.
                foreach (var file in Directory.GetFiles(folder))
                {
                    if (AssetPacks.IsFontFile(file)) names.Add(Path.GetFileName(file));
                }
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not read the fonts folder: {e.Message}");
            }

            return names;
        }

        private static void WriteAbout(string directory, BackupReason reason, string by,
                                       string label, bool withAssets)
        {
            try
            {
                var stats = StatusCardStats();

                var about = new JObject
                {
                    ["at"] = DateTime.Now.ToString("o"),
                    ["reason"] = reason.ToString(),
                    ["lines"] = stats.Key,
                    ["by_hand"] = stats.Value,
                    ["assets"] = withAssets,
                };

                if (!string.IsNullOrEmpty(by)) about["by"] = by;
                if (!string.IsNullOrEmpty(label)) about["label"] = label;
                if (!string.IsNullOrEmpty(TranslatorCore.FileUuid)) about["uuid"] = TranslatorCore.FileUuid;

                // 🔴 Written from here on, so the question stops being asked. What a copy translates
                // lives in the saved file; the description is what a list of copies is drawn from,
                // and opening every file to draw a row is an access per row for a decoration.
                // ⚠ `languages` marks them as LOOKED FOR, which is not the same as found: a
                // translation that names no language must not be reopened on every draw for ever.
                // ⚠ What the COPY says, read from the file just saved — as the Manager writes it
                // (TranslationBackupStore.LanguagesIn). The game's setting said "auto" where the
                // file says nothing, and a game re-targeted since would have its copy claim the new
                // language (2026-10-15: the two products' rows differed on the same fact).
                var copied = Path.Combine(directory, TranslationFile);
                var saved = File.Exists(copied) ? JObject.Parse(File.ReadAllText(copied)) : null;
                about["languages"] = true;
                about["source_language"] = saved?["_source_language"]?.Value<string>();
                about["target_language"] = saved?["_target_language"]?.Value<string>();

                File.WriteAllText(Path.Combine(directory, Backups.AboutFileName),
                                  about.ToString(Newtonsoft.Json.Formatting.Indented));
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not describe the copy: {e.Message}");
            }
        }

        /// <summary>Lines, and of those the ones a human wrote or settled.</summary>
        private static KeyValuePair<int, int> StatusCardStats()
        {
            var lines = 0;
            var byHand = 0;

            // A copy taken under the lock: the worker may be adding a line while this counts, and
            // walking the map itself then throws — which the catch that stood here answered with
            // a silent 0.
            {
                foreach (var entry in TranslatorCore.TranslationLines())
                {
                    lines++;

                    // 🔴 **The value, not the tag alone.** This listed H, V and S — and so counted
                    // every CAPTURED line as somebody's work, since a capture is tagged H with
                    // nothing in it. A game played once in capture-only mode reported a hundred
                    // and twenty-eight lines "by hand" that nobody had written, on a row whose
                    // whole purpose is telling one backup from another.
                    if (Merge.IsByHand(entry.Value?.Tag, entry.Value?.Value)) byHand++;
                }
            }

            return new KeyValuePair<int, int>(lines, byHand);
        }

        // ── Rotation ──────────────────────────────────────────────────────

        private static void Prune()
        {
            try
            {
                if (Folder == null) return;

                // 🔴 Through Delete, so the files older versions left rotate too (2026-09-25): the
                // socle counts them among the automatic copies, and joining an id that is a loose
                // file to the backups folder named a directory that never exists — so they were
                // listed for ever and never dropped. Keep still takes one out of the cycle.
                foreach (var id in Backups.AutomaticToDrop(List()))
                    Delete(id);
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not drop the oldest copies: {e.Message}");
            }
        }

        // ── Acting on one ─────────────────────────────────────────────────

        /// <summary>
        /// Puts a copy back in place, after keeping what stands there now.
        ///
        /// 🔴 The current state is kept FIRST, as an automatic copy. Restoring is the one act here
        /// that replaces work, and it must be as undoable as everything else — somebody who picks
        /// the wrong row has to be able to walk back out of it.
        /// </summary>
        public static bool Restore(string id)
        {
            try
            {
                var root = Folder;
                if (root == null) return false;

                TakeAutomatic(BackupReason.Restored);

                // A copy an older version left: one loose file, no ancestor of its own.
                if (LegacyPath(id) is { } loose)
                {
                    if (!File.Exists(loose)) return false;

                    File.Copy(loose, TranslatorCore.CachePath, overwrite: true);

                    // ⚠ The stale ancestor goes rather than staying to describe an agreement that
                    // never happened. A blind first merge is a known state; a wrong base is not.
                    var stale = TranslationFiles.AncestorOf(TranslatorCore.CachePath);
                    if (File.Exists(stale)) File.Delete(stale);

                    TranslatorCore.ReloadCache(TranslationReload.Replaced);
                    TranslatorCore.LogInfo($"[Backups] Put {id} back");
                    return true;
                }

                var directory = Path.Combine(root, id);
                var source = Path.Combine(directory, TranslationFile);
                if (!File.Exists(source)) return false;

                File.Copy(source, TranslatorCore.CachePath, overwrite: true);
                StateLanguages(directory, TranslatorCore.CachePath);

                // The ancestor of the copy, or none at all — never the one belonging to the file
                // we have just replaced. See the note where copies are taken.
                var ancestorTarget = TranslationFiles.AncestorOf(TranslatorCore.CachePath);
                var ancestorSource = Path.Combine(directory, AncestorFile);

                if (File.Exists(ancestorSource)) File.Copy(ancestorSource, ancestorTarget, overwrite: true);
                else if (File.Exists(ancestorTarget)) File.Delete(ancestorTarget);

                RestoreAssets(directory);

                // Straight into the running game, exactly as a downloaded translation is: a file on
                // disk the game has not read is a restore that appears not to have happened.
                TranslatorCore.ReloadCache(TranslationReload.Replaced);

                TranslatorCore.LogInfo($"[Backups] Put {id} back");
                return true;
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not put {id} back: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// A file put back that names no language states the pair its backup's description holds (user, 2026-11-24): a file downloaded before it was ever played carries
        /// none, so it came back with no flags and the game's language stayed where it was. Only a key the file lacks, only a settled language — the Manager does the same
        /// (TranslationBackupStore.StateLanguages).
        /// </summary>
        private static void StateLanguages(string directory, string restored)
        {
            try
            {
                var aboutPath = Path.Combine(directory, Backups.AboutFileName);
                if (!File.Exists(aboutPath)) return;
                var about = JObject.Parse(File.ReadAllText(aboutPath));
                string from = about["source_language"]?.Type == JTokenType.String ? about.Value<string>("source_language") : null;
                string into = about["target_language"]?.Type == JTokenType.String ? about.Value<string>("target_language") : null;
                if (!Languages.IsSettled(from) && !Languages.IsSettled(into)) return;
                var file = JObject.Parse(File.ReadAllText(restored));
                bool changed = false;
                if (Languages.IsSettled(from) && file["_source_language"] == null) { file["_source_language"] = from; changed = true; }
                if (Languages.IsSettled(into) && file["_target_language"] == null) { file["_target_language"] = into; changed = true; }
                if (changed) File.WriteAllText(restored, file.ToString(Newtonsoft.Json.Formatting.Indented));
            }
            catch (Exception e)
            {
                // the file is back either way; it only goes without its languages — said
                TranslatorCore.LogWarning($"[Backups] Could not state the languages of the copy put back: {e.Message}");
            }
        }

        private static void RestoreAssets(string directory)
        {
            foreach (var folder in Backups.AssetFolders)
            {
                try
                {
                    var source = Path.Combine(directory, folder);
                    if (!Directory.Exists(source)) continue;

                    var target = Path.Combine(TranslatorCore.ModFolder, folder);
                    Directory.CreateDirectory(target);

                    foreach (var file in Directory.GetFiles(source))
                        File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
                }
                catch (Exception e)
                {
                    TranslatorCore.LogWarning($"[Backups] Could not put back {folder}: {e.Message}");
                }
            }
        }

        /// <summary>Removes one copy. Only ever called about a copy somebody chose to keep.</summary>
        public static bool Delete(string id)
        {
            try
            {
                var root = Folder;
                if (root == null) return false;

                if (LegacyPath(id) is { } loose)
                {
                    if (!File.Exists(loose)) return false;

                    File.Delete(loose);
                    return true;
                }

                var directory = Path.Combine(root, id);
                if (!Directory.Exists(directory)) return false;

                Directory.Delete(directory, recursive: true);
                return true;
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not delete {id}: {e.Message}");
                return false;
            }
        }

        /// <summary>
        /// Moves an automatic copy into the deliberate ones, so it stops rotating.
        ///
        /// ⚠ The gesture that closes the loop between the two lists: somebody recognises "the one
        /// from before the merge" and keeps it, instead of watching it age out.
        /// </summary>
        public static bool Keep(string id)
        {
            try
            {
                var root = Folder;
                if (root == null) return false;

                var entries = List();
                if (!Backups.CanSaveAnother(entries)) return false;

                // ⚠ A loose file is promoted by being moved INTO a proper folder: it has no
                // description of its own, and left where it is the next tidy-up owns its fate.
                if (LegacyPath(id) is { } loose)
                {
                    if (!File.Exists(loose)) return false;

                    Directory.CreateDirectory(root);
                    var home = Path.Combine(root, UniqueId(root, BackupReason.Saved));
                    Directory.CreateDirectory(home);

                    File.Move(loose, Path.Combine(home, TranslationFile));
                    WriteAbout(home, BackupReason.Saved, by: null, label: null, withAssets: false);
                    return true;
                }

                var directory = Path.Combine(root, id);
                if (!Directory.Exists(directory)) return false;

                var moved = Path.Combine(root, Backups.NewId(BackupReason.Saved, StampOf(id)));
                if (Directory.Exists(moved)) return false;

                // 🔴 **A COPY, never a move.** Keeping one is a decision about a copy of your own;
                // the automatic rotation is a separate mechanism that has to go on rotating.
                // Moving the folder took the row out of the automatic list, so deciding to keep a
                // copy made that list shorter — which reads as having lost one.
                CopyFolder(directory, moved);

                // ⚠ The reason it was taken is KEPT, not overwritten with "Saved by you". "Before
                // installing @Seniorito's translation" is why this copy is worth keeping; losing
                // that at the moment somebody decides to keep it would be perverse.
                Retouch(moved, about =>
                {
                    about["kept"] = true;
                    return about;
                });

                return true;
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not keep {id}: {e.Message}");
                return false;
            }
        }

        /// <summary>What somebody calls a copy. Only meaningful on one they chose to keep.</summary>
        public static bool Rename(string id, string label)
        {
            try
            {
                var root = Folder;
                if (root == null) return false;

                var directory = Path.Combine(root, id);
                if (!Directory.Exists(directory)) return false;

                Retouch(directory, about =>
                {
                    if (string.IsNullOrWhiteSpace(label)) about.Remove("label");
                    else about["label"] = label.Trim();

                    return about;
                });

                return true;
            }
            catch (Exception e)
            {
                TranslatorCore.LogWarning($"[Backups] Could not rename {id}: {e.Message}");
                return false;
            }
        }

        private static void Retouch(string directory, Func<JObject, JObject> change)
        {
            var path = Path.Combine(directory, Backups.AboutFileName);

            var about = File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : new JObject();
            about = change(about);

            File.WriteAllText(path, about.ToString(Newtonsoft.Json.Formatting.Indented));
        }
    }
}
