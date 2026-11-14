using System;
using System.Collections.Generic;
using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core.UI.Components
{
    /// <summary>
    /// The term zone: what a term IS, beside the sentence that cites it — to the RIGHT of it, never over it (the part
    /// <c>screens/parts/term-zone.json</c>, instantiated into the host an editing screen leaves for it). READ ONLY here: the term's
    /// words, its written forms, how many sentences cite it. What it writes comes with the next step.
    ///
    /// The zone never decides where it stands or how wide the window is: the screen that holds it does (it opens the zone, widens
    /// itself or hides the sentence's list when the canvas has no room, and goes back when the zone says <c>closeTerm</c>).
    /// </summary>
    internal sealed class TermZone
    {
        private static readonly ScreenDocument Part = ScreenDocument.FromEmbedded("parts/term-zone");

        private BuiltScreen _zone;
        private Host _forms;
        private LabelHandle _formsCaption;
        private LabelHandle _gone;
        private Action _close;

        /// <summary>The term shown now; null when the zone is closed.</summary>
        public string Open { get; private set; }

        /// <summary>The zone, built once into the host, hidden until a term is shown.</summary>
        public void CreateUI(Host parent, Action close)
        {
            _close = close;
            _zone = ScreenBuilder.Part(Part, "Zone", parent, act => act == "closeTerm" ? (Action)(() => _close?.Invoke()) : null);
            _forms = _zone.Host("FormsHost");
            _formsCaption = _zone.Label("FormsCaption");
            _gone = _zone.Label("ZoneGone");
            parent.Visible = false;
        }

        /// <summary>Show a term, read now from the file; a key that is no line any more says so.</summary>
        public void Show(Host parent, TermView term)
        {
            Open = term.Key;
            _zone.Say("zoneKey", term.Key ?? string.Empty);
            _zone.Say("zoneWord", term.Exists ? term.Word ?? string.Empty : string.Empty);
            _zone.Say("zoneUsed", term.Exists ? term.UsedIn.ToString(System.Globalization.CultureInfo.InvariantCulture) : "0");
            _gone.Visible = !term.Exists;

            _forms.Clear();
            bool any = term.Exists && term.Forms != null && term.Forms.Count > 0;
            if (any)
                foreach (var form in term.Forms)
                {
                    var row = _zone.Instantiate("FormRow", _forms, _ => null);
                    row.Say("formId", form.Key);
                    row.Say("formText", form.Value);
                }
            _formsCaption.Visible = any;
            _forms.Visible = any;
            parent.Visible = true;
        }

        /// <summary>Close it: hidden, no term kept.</summary>
        public void Hide(Host parent)
        {
            Open = null;
            parent.Visible = false;
        }
    }
}
