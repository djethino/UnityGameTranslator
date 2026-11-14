using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// What a save from an editor row came to: written, not written and why, or a QUESTION the person must answer first
    /// (<see cref="TranslatorCore.SaveFromEditor"/>). Pure; the row keeps <see cref="Edit"/> between its calls.
    /// </summary>
    public sealed class EditorSave
    {
        /// <summary>The line was written (nothing to say, nothing to ask).</summary>
        public static readonly EditorSave Done = new EditorSave();

        /// <summary>ONE sentence of interface English saying why nothing was written; null when it was, or when a question is open.</summary>
        public string NotSaved { get; private set; }

        /// <summary>Words of a link were changed and nobody has said what they are: ask it, answer it on <see cref="Edit"/>, save again.</summary>
        public EditQuestion? Question { get; private set; }

        /// <summary>With a question: the edit to keep (the words typed and every answer already given are in it).</summary>
        public LineEdit? Edit { get; private set; }

        public static EditorSave Not(string why) => new EditorSave { NotSaved = why };
        public static EditorSave Asking(EditQuestion question, LineEdit edit) => new EditorSave { Question = question, Edit = edit };
    }

    /// <summary>The words an editor row says about the question it asks — the site's (<c>editor.question</c>), the same in every editor.</summary>
    public static class EditorQuestions
    {
        /// <summary>« “words” is a new form of “term”. Apply to: » — the two answers are « All texts » and « Only this text ».</summary>
        public static string Words(EditQuestion question)
            => "“" + question.Text + "” is a new form of “" + question.Entry + "”. Apply to:";

        public const string AllTexts = "All texts";
        public const string OnlyThisText = "Only this text";
        /// <summary>Said on the status line when Save is pressed while a question is open.</summary>
        public const string AnswerFirst = "Answer the question first.";
    }
}
