using System;
using System.Collections.Generic;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// The fields of the format 2 one line of a translation holds, as the mod keeps them in memory.
    ///
    /// 🔴 **IMMUTABLE, and that is what makes copying free.** A line of the format 1 holds none (its
    /// <see cref="TranslationEntry.Fields"/> is null — no allocation, no conversion, nothing on the
    /// path a text takes to the screen). A line that holds some shares this object between its
    /// copies; whoever changes a field builds a NEW one and puts it on the line, so a snapshot
    /// taken before can never see the change.
    ///
    /// ⚠ The members are the socle's own types (<see cref="TranslationLine"/>, <see cref="LineLink"/>,
    /// <see cref="LineUse"/>), and the shape is theirs: what the hash writes, what the merge
    /// compares. This class adds nothing the socle does not know — it is the place a
    /// <see cref="TranslationEntry"/> keeps them.
    ///
    /// ⚠ Pure by contract (linked by Core.Checks).
    /// </summary>
    public sealed class LineFields
    {
        /// <summary>Holds nothing: the base a merge adds one field to when a line had none. Never put on a line as it is.</summary>
        public static readonly LineFields None = new LineFields(false, null, null, null, null, null, null);

        public bool Term { get; }
        public IReadOnlyList<KeyValuePair<string, string>> Forms { get; }
        public IReadOnlyList<KeyValuePair<string, LineUse>> Use { get; }
        public IReadOnlyList<KeyValuePair<string, string>> Class { get; }
        public string Oracle { get; }
        public IReadOnlyList<LineLink> Links { get; }
        public IReadOnlyList<string> Unlinked { get; }

        public LineFields(bool term, IReadOnlyList<KeyValuePair<string, string>> forms,
                          IReadOnlyList<KeyValuePair<string, LineUse>> use,
                          IReadOnlyList<KeyValuePair<string, string>> @class, string oracle,
                          IReadOnlyList<LineLink> links, IReadOnlyList<string> unlinked)
        {
            Term = term;
            Forms = Held(forms);
            Use = Held(use);
            Class = Held(@class);
            Oracle = string.IsNullOrEmpty(oracle) ? null : oracle;
            Links = Held(links);
            Unlinked = Held(unlinked);
        }

        /// <summary>« The file holds no such field » is null, never an empty list: one spelling of absent.</summary>
        private static IReadOnlyList<T> Held<T>(IReadOnlyList<T> list)
        {
            if (list == null || list.Count == 0) return null;
            var copy = new T[list.Count];
            for (int i = 0; i < copy.Length; i++) copy[i] = list[i];
            return copy;
        }

        /// <summary>Does this hold anything at all — the socle's own question (<see cref="TranslationLine.HasFormat2Fields"/>).</summary>
        public bool IsEmpty => !Term && Forms == null && Use == null && Class == null
                               && Oracle == null && Links == null && Unlinked == null;

        /// <summary>The fields of a socle line, or null when it holds none.</summary>
        public static LineFields Of(TranslationLine line)
        {
            if (!line.HasFormat2Fields) return null;
            var fields = new LineFields(line.Term, line.Forms, line.Use, line.Class, line.Oracle, line.Links, line.Unlinked);
            return fields.IsEmpty ? null : fields;
        }

        /// <summary>Put these fields on a socle line (the text and the tag are the caller's).</summary>
        public void PutOn(ref TranslationLine line)
        {
            line.Term = Term;
            line.Forms = Forms;
            line.Use = Use;
            line.Class = Class;
            line.Oracle = Oracle;
            line.Links = Links;
            line.Unlinked = Unlinked;
        }

        /// <summary>The same fields with other links — a merge that settled them link by link.</summary>
        public LineFields WithLinks(IReadOnlyList<LineLink> links) =>
            new LineFields(Term, Forms, Use, Class, Oracle, links, Unlinked);

        /// <summary>The same fields with other refused entries.</summary>
        public LineFields WithUnlinked(IReadOnlyList<string> unlinked) =>
            new LineFields(Term, Forms, Use, Class, Oracle, Links, unlinked);

        /// <summary>The same fields with one written form more (an id given once, never reused: the one holding it is replaced).</summary>
        public LineFields WithForm(string id, string text)
        {
            var forms = new List<KeyValuePair<string, string>>();
            bool replaced = false;
            if (Forms != null)
                foreach (var form in Forms)
                {
                    if (form.Key == id) { forms.Add(new KeyValuePair<string, string>(id, text)); replaced = true; }
                    else forms.Add(form);
                }
            if (!replaced) forms.Add(new KeyValuePair<string, string>(id, text));
            return new LineFields(Term, forms, Use, Class, Oracle, Links, Unlinked);
        }

        /// <summary>The same fields without any link (the words they were written for are gone).</summary>
        public LineFields WithoutLinks() => WithLinks(null);

        /// <summary>Same fields, compared the way the hash writes them (<see cref="TranslationLine.SameFields"/>); null is none.</summary>
        public static bool Same(LineFields a, LineFields b)
        {
            if (ReferenceEquals(a, b)) return true;
            var la = new TranslationLine(null, null);
            var lb = new TranslationLine(null, null);
            a?.PutOn(ref la);
            b?.PutOn(ref lb);
            return TranslationLine.SameFields(la, lb);
        }
    }
}
