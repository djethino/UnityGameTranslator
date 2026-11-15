using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// What the translation server's state says to the worker, the door that queues a text, and the corner — two facts that are NOT the same:
    ///
    ///  · <b>unreachable</b>: the request never left the machine (a firewall, no network, a refused port) — it fails at once;
    ///  · <b>silent</b>: the server was reached and said nothing in time (busy, a model too slow, a swallowed request) — it fails
    ///    after the whole wait.
    ///
    /// The words differ (the corner says which) and so does what is done:
    ///
    ///  · unreachable HOLDS the queue (<see cref="Waits"/>): nothing is taken, the line that met it goes back whole, and an EVENT — a scene
    ///    loaded, the settings saved, a connection test that worked (<see cref="TryAgain"/>) — lets one line through, which either gets an
    ///    answer (everything resumes) or holds the queue again. A request that fails at once, asked at every turn, would empty the queue in seconds;
    ///  · silent does NOT hold anything (2026-11-15, the user: « si on a fait ça c'est qu'il y a une raison »): the request itself IS the wait,
    ///    so the line is asked again by itself, one request at a time (<see cref="Admits"/>), and the screen owes it until the server answers.
    ///    A system outside the mod that emits no signal when it is free again is the one place where asking is the only way to know.
    ///
    /// ⚠ Pure and thread-safe by volatile reads (the worker reads, the main thread and the HTTP callbacks write), so the sequences are replayed
    /// in Core.Checks without a game.
    /// </summary>
    public sealed class BackendHold
    {
        private volatile ConnectionProblem _unreachable = ConnectionProblem.None;
        private volatile bool _silent;
        private volatile bool _again;

        /// <summary>Why the server cannot be reached, or None.</summary>
        public ConnectionProblem Unreachable => _unreachable;

        /// <summary>The server was reached and no answer came in time, and none since.</summary>
        public bool Silent => _silent;

        /// <summary>Either fact holds: the corner speaks of it instead of the queue.</summary>
        public bool Holds => _unreachable != ConnectionProblem.None || _silent;

        /// <summary>
        /// The worker must not take a line now: the server cannot be reached and no event has asked for a try. Never true for a silent server —
        /// its line is asked again at once, and the request is the wait.
        /// </summary>
        public bool Waits => _unreachable != ConnectionProblem.None && !_again;

        /// <summary>
        /// Whether a text may join the queue now. While the server is silent, nothing joins a queue that already holds the line being asked, or
        /// while a line is in flight: a queue filling behind a server that does not answer is work nobody will get, and every entry would carry its
        /// own notice. When the queue is empty, ONE text goes in — and that one is the next request.
        /// </summary>
        public bool Admits(int queued, bool translating) => !(_silent && (queued > 0 || translating));

        /// <summary>The request never left the machine. Returns whether this is news (it was not held for this reason).</summary>
        public bool NoteUnreachable(ConnectionProblem problem)
        {
            bool news = _unreachable == ConnectionProblem.None;
            _unreachable = problem;
            return news;
        }

        /// <summary>No answer came in time. Returns whether this is news (it was not silent already): said once, not at every line.</summary>
        public bool NoteSilent()
        {
            bool news = !_silent;
            _silent = true;
            return news;
        }

        /// <summary>
        /// The server answered a request — whichever, a translation or a test. Both facts end. Returns whether the queue was held
        /// for the unreachable fact (the log says the queue resumes).
        /// </summary>
        public bool Answered()
        {
            _silent = false;
            _again = false;
            bool was = _unreachable != ConnectionProblem.None;
            _unreachable = ConnectionProblem.None;
            return was;
        }

        /// <summary>An event that can have changed the answer of a server that could not be reached: one line may be tried. Does nothing while nothing holds.</summary>
        public void TryAgain()
        {
            if (_unreachable != ConnectionProblem.None) _again = true;
        }

        /// <summary>The worker took a line: the try asked for is happening, and the next one waits for its own event unless this one is answered.</summary>
        public void LineTaken() => _again = false;
    }
}
