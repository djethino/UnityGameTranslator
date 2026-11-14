using System;
using System.Collections.Generic;

namespace UnityGameTranslator.Core
{
    /// <summary>
    /// Which of a great many anchors a text holds, found in ONE pass over the text whatever their number (Aho–Corasick).
    ///
    /// A template of the file (a key with holes) is worth trying on a text only if its longest fixed run of text — its anchor —
    /// is in the text. Asked of each template in turn, that is linear in the number of templates for every text the file does not
    /// know: 0.6 ms a text at 20 000 templates, measured. Here the anchors are one trie, each node knowing the node to fall back
    /// to when the next character does not follow, so the text is read once: 0.02–0.07 ms at 20 000. An index by the anchor's first
    /// two characters was measured too and is no better (the pairs of a language recur in every text).
    ///
    /// No script is named: a character is a character (a UTF-16 unit), and the cost of building does not depend on how many
    /// characters a script has — the fall-back of a node is worked out from the children it has, never from an alphabet.
    ///
    /// Built whole (<see cref="Build"/>) and read; a key that arrives afterwards is the caller's to hold apart until the next
    /// build. Pure by contract: linked by Core.Checks.
    /// </summary>
    internal sealed class AnchorAutomaton
    {
        private readonly Dictionary<long, int> _edge = new Dictionary<long, int>();   // (node, character) → node
        private List<List<KeyValuePair<char, int>>> _children = new List<List<KeyValuePair<char, int>>> { new List<KeyValuePair<char, int>>() };
        private int[] _fail;
        private int[] _outLink;                                                         // the nearest node down the fall-back chain that ends an anchor
        private int[][] _endsByNode;                                                    // the ids whose anchor ends at a node
        private readonly Dictionary<int, List<int>> _endsBuilding = new Dictionary<int, List<int>>();
        private int _nodes = 1;
        private bool _built;

        public int Nodes => _nodes;

        /// <summary>Anchor <paramref name="anchor"/> (not empty) belongs to <paramref name="id"/>.</summary>
        public void Add(string anchor, int id)
        {
            if (_built) throw new InvalidOperationException("the automaton is built whole");
            if (string.IsNullOrEmpty(anchor)) return;
            int node = 0;
            foreach (char c in anchor)
            {
                long key = ((long)node << 16) | c;
                if (!_edge.TryGetValue(key, out int next))
                {
                    next = _nodes++;
                    _edge[key] = next;
                    _children.Add(new List<KeyValuePair<char, int>>());
                    _children[node].Add(new KeyValuePair<char, int>(c, next));
                }
                node = next;
            }
            if (!_endsBuilding.TryGetValue(node, out var ids)) _endsBuilding[node] = ids = new List<int>();
            ids.Add(id);
        }

        /// <summary>The fall-back of every node, worked out from the children each has; nothing may be added after.</summary>
        public void Build()
        {
            _fail = new int[_nodes];
            _outLink = new int[_nodes];
            var hasEnds = new bool[_nodes];
            var ends = new int[_nodes][];
            foreach (var pair in _endsBuilding) { ends[pair.Key] = pair.Value.ToArray(); hasEnds[pair.Key] = true; }
            _endsByNode = ends;
            var queue = new Queue<int>();
            foreach (var child in _children[0]) queue.Enqueue(child.Value);
            while (queue.Count > 0)
            {
                int node = queue.Dequeue();
                foreach (var pair in _children[node])
                {
                    char c = pair.Key; int child = pair.Value;
                    int f = _fail[node];
                    while (f != 0 && !_edge.ContainsKey(((long)f << 16) | c)) f = _fail[f];
                    _fail[child] = _edge.TryGetValue(((long)f << 16) | c, out int to) ? to : 0;
                    _outLink[child] = hasEnds[_fail[child]] ? _fail[child] : _outLink[_fail[child]];
                    queue.Enqueue(child);
                }
            }
            _children = null;
            _endsBuilding.Clear();
            _built = true;
        }

        /// <summary>The ids whose anchor is in <paramref name="text"/>, into <paramref name="into"/> (a set the caller empties).</summary>
        public void Candidates(string text, HashSet<int> into)
        {
            if (!_built || _nodes == 1) return;
            int node = 0;
            foreach (char c in text)
            {
                while (node != 0 && !_edge.ContainsKey(((long)node << 16) | c)) node = _fail[node];
                if (_edge.TryGetValue(((long)node << 16) | c, out int next)) node = next;
                for (int n = _endsByNode[node] != null ? node : _outLink[node]; n != 0; n = _outLink[n])
                    foreach (int id in _endsByNode[n]) into.Add(id);
            }
        }
    }
}
