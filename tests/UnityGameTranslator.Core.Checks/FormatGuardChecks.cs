using System;
using Newtonsoft.Json.Linq;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.Checks
{
    /// <summary>
    /// A translation of the format 2 is never sent to a server that keeps the format 1 (common <c>Uploads.FormatWall</c>): the mod reads what the
    /// server says it keeps (<c>format</c> of check-uuid, additive — absent is the format 1), and tells the socle what its file CONTAINS.
    /// </summary>
    internal static class FormatGuardChecks
    {
        public static void Run(Action<bool, string, string> check)
        {
            var without = ApiReaders.ReadUuidCheck(JObject.Parse("{\"exists\":false,\"role\":\"none\"}"));
            var with = ApiReaders.ReadUuidCheck(JObject.Parse("{\"exists\":false,\"role\":\"none\",\"format\":2}"));
            check(without.KeepsFormat == null && with.KeepsFormat == 2, "check-uuid's `format` is read, and its absence stays absent (the server keeps the format 1)", "ApiReaders.ReadUuidCheck");

            // a stream does not carry it: the last check's answer is kept, and a new one replaces it
            var first = ApiReaders.ReadSyncState(JObject.Parse("{\"exists\":true,\"role\":\"main\",\"format\":2}"), null, "me");
            var later = ApiReaders.ReadSyncState(JObject.Parse("{\"exists\":true,\"role\":\"main\"}"), first, "me");
            var lower = ApiReaders.ReadSyncState(JObject.Parse("{\"exists\":true,\"role\":\"main\",\"format\":1}"), later, "me");
            check(first.KeepsFormat == 2 && later.KeepsFormat == 2 && lower.KeepsFormat == 1,
                "a stream that does not say what the server keeps leaves what the last check said", "absent is unknown for a stream, never « the format 1 »");

            ServerFacts Server(int? keeps, bool asked = true) => ServerTranslationState.FactsOf(new ServerTranslationState { Checked = asked, Exists = true, KeepsFormat = keeps });
            LocalFacts File(int format) => new LocalFacts { FileFormat = format };
            check(Uploads.FormatWall(UploadAct.Update, File(2), Server(null)) != null && Uploads.FormatWall(UploadAct.Upload, File(2), Server(1)) != null,
                "a file of the format 2 is not sent to a server that says nothing, or keeps the format 1", "Uploads.FormatWall");
            check(Uploads.FormatWall(UploadAct.Update, File(2), Server(2)) == null && Uploads.FormatWall(UploadAct.Update, File(1), Server(null)) == null,
                "a server that keeps the format 2 takes it, and a file of the format 1 goes to every server", "no wall");
            check(Uploads.FormatWall(UploadAct.Fork, File(2), Server(null)) == null && Uploads.FormatWall(UploadAct.Update, File(2), Server(null, asked: false)) == null,
                "a fork is local, and a server not asked yet has said nothing", "no wall");

            // what a person is told, once, when she takes a file beyond the format 1: the socle's sentence, whatever the format is
            string wordingPath = FormatTwoIndexChecks.Find(System.IO.Path.Combine("common", "spec", "wording.json"));
            if (wordingPath != null)
            {
                string older = (string)((JObject)JObject.Parse(System.IO.File.ReadAllText(wordingPath))["entries"])["format.older_mods"]["text"];
                check(TranslationFormat.OlderModsCannotRead(2) == older.Replace("{format}", "2") && TranslationFormat.OlderModsCannotRead(3) == older.Replace("{format}", "3"),
                    "the sentence said to whoever takes a file of the format 2 is the socle's, with the file's format in it", TranslationFormat.OlderModsCannotRead(2));
            }
            string manager = System.IO.File.ReadAllText(FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "UI", "TranslatorUIManager.cs")));
            check(manager.Contains("WithTheFormat(\"Downloaded successfully!\", translation)") && manager.Contains("WithTheFormat(\"Merged successfully!\", translation)")
                  && manager.Contains("TranslationFormat.OlderModsCannotRead(translation.FormatVersion)"),
                "a download and a merge say it, once, at the moment the translation is taken", "TranslatorUIManager.WithTheFormat");

            // the file's format is what it CONTAINS, said by the one door that builds the facts
            string facts = System.IO.File.ReadAllText(FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "Engine", "StandingFacts.cs")));
            string core = System.IO.File.ReadAllText(FormatTwoIndexChecks.Find(System.IO.Path.Combine("UnityGameTranslator.Core", "TranslatorCore.cs")));
            int at = core.IndexOf("internal static int ContentFormat", StringComparison.Ordinal);
            string body = at < 0 ? "" : core.Substring(at, Math.Min(600, core.Length - at));
            check(facts.Contains("FileFormat = TranslatorCore.ContentFormat") && body.Contains("TranslationFormat.OfContent(") && !body.Contains("TranslationFormat.Current"),
                "the format of the file handed to the socle is that of its content, never the format this mod reads", "StandingFacts.Local → TranslatorCore.ContentFormat");
        }
    }
}
