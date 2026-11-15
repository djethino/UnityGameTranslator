using UnityGameTranslator.Common;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// Why the worker is not taking lines, and what lifts it — one state for two facts that are NOT the same:
    ///
    ///  · <b>unreachable</b>: the request never left the machine (a firewall, no network, a refused port) — it fails at once;
    ///  · <b>silent</b>: the server was reached and said nothing in time (busy, a model too slow, a swallowed request) — it fails
    ///    after the whole wait.
    ///
    /// The words differ (the corner says which), the consequence is the same, and it is the project's rule of waiting: while either holds,
    /// <b>nothing is taken from the queue</b>, and the line that met it is put back whole (<see cref="WorkerOutcome"/>). What makes one more
    /// try worthwhile is an EVENT — a scene loaded, the settings saved, a connection test that worked (<see cref="TryAgain"/>) — never a
    /// delay: a held queue stays held for as long as nothing happens, and a try is ONE line, which either gets an answer (everything resumes)
    /// or holds the queue again.
    ///
    /// ⚠ Pure and thread-safe by volatile reads (the worker reads, the main thread and the HTTP callbacks write), so the sequence — a silence,
    /// the queue held, the line kept, an event, the same line tried once — is replayed in Core.Checks without a game.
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

        /// <summary>The worker must not take a line now: a fact holds and no event has asked for a try.</summary>
        public bool Waits => Holds && !_again;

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

        /// <summary>An event that can have changed the answer: one line may be tried. Does nothing while nothing holds.</summary>
        public void TryAgain()
        {
            if (Holds) _again = true;
        }

        /// <summary>The worker took a line: the try asked for is happening, and the next one waits for its own event unless this one is answered.</summary>
        public void LineTaken() => _again = false;
    }
}
