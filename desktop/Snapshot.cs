using System;
using System.Collections.Generic;
using System.Linq;

// Snapshot -> ref -> generation model, mirroring the contract used by
// Windows desktop MCP servers (scoped snapshots, root_ref drill-down,
// stale-snapshot rejection, PARTIAL/truncated markers, diff deltas).
// This file is UIA-free: callers hand it a RawNode tree and get back
// flat, referenceable nodes. ChatBridge.cs owns the UIA -> RawNode walk.

internal class RawNode {
    public string Role = "";
    public string Name = "";
    public string Value = "";
    public string ClassName = "";
    public readonly List<string> State = new List<string>();
    public readonly List<RawNode> Children = new List<RawNode>();
}

internal class SnapNode {
    public string Ref = "";
    public int Generation;
    public string Role = "";
    public string Name = "";
    public string Value = "";
    public string ClassName = "";
    public readonly List<string> State = new List<string>();
    public int Depth;
    public string ParentRef = "";
    public bool Truncated;
    public int OmittedChildren;
    // "not shown" must never read as "no children": a cut node carries
    // the count of children the budget did not reach.
    public string DisplayName {
        get {
            return Truncated
                ? Name + " [truncated — " + OmittedChildren +
                  " children, not all shown]"
                : Name;
        }
    }
    public string Signature() {
        return Role + "" + Name + "" + Value + "" +
               string.Join(",", State.OrderBy(s => s));
    }
}

internal class SnapshotDiff {
    public readonly List<SnapNode> Added = new List<SnapNode>();
    public readonly List<SnapNode> Changed = new List<SnapNode>();
    public readonly List<SnapNode> Removed = new List<SnapNode>();
}

internal sealed class Snapshot {
    public int Generation;
    public bool Partial;
    public int Budget;
    public readonly List<SnapNode> Nodes = new List<SnapNode>();
    int nextIndex;

    public SnapNode Find(string reference) {
        foreach (var n in Nodes) if (n.Ref == reference) return n;
        return null;
    }

    // Resolve a ref for Act(). Refs embed the generation that issued
    // them; a ref from any other generation is stale and is REJECTED —
    // never silently re-resolved to a lookalike node.
    public bool TryResolve(string reference, out SnapNode node, out string error) {
        node = null; error = null;
        if (string.IsNullOrEmpty(reference)) { error = "empty_ref"; return false; }
        var genPart = reference.StartsWith("w") ? reference.Substring(1) : reference;
        int eIdx = genPart.IndexOf('e');
        int gen, idx;
        if (eIdx < 0 ||
            !int.TryParse(genPart.Substring(0, eIdx), out gen) ||
            !int.TryParse(genPart.Substring(eIdx + 1), out idx)) {
            error = "malformed_ref"; return false;
        }
        if (gen != Generation) { error = "stale_ref"; return false; }
        node = Find(reference);
        if (node == null) { error = "unknown_ref"; return false; }
        return true;
    }

    // Full rebuild. generation increments; every ref is re-issued.
    public static Snapshot Build(RawNode root, int budget = 2000,
                                 int generation = 0) {
        var snap = new Snapshot { Generation = generation, Budget = budget };
        if (root == null) return snap;
        snap.nextIndex = 0;
        Emit(snap, root, null, 0, ref budget);
        return snap;
    }

    static void Emit(Snapshot snap, RawNode raw, string parentRef, int depth,
                     ref int budget) {
        if (budget <= 0 || raw == null) {
            if (raw != null && parentRef != null) {
                var p = snap.Find(parentRef);
                if (p != null) { p.Truncated = true; p.OmittedChildren++; snap.Partial = true; }
            }
            return;
        }
        var node = new SnapNode {
            Ref = "w" + snap.Generation + "e" + snap.nextIndex++,
            Generation = snap.Generation,
            Role = raw.Role ?? "", Name = raw.Name ?? "",
            Value = raw.Value ?? "", ClassName = raw.ClassName ?? "",
            Depth = depth, ParentRef = parentRef ?? "",
        };
        node.State.AddRange(raw.State ?? new List<string>());
        snap.Nodes.Add(node);
        budget--;

        var kids = raw.Children ?? new List<RawNode>();
        int included = 0;
        foreach (var kid in kids) {
            if (budget <= 0) {
                node.Truncated = true;
                node.OmittedChildren = kids.Count - included;
                snap.Partial = true;
                break;
            }
            Emit(snap, kid, node.Ref, depth + 1, ref budget);
            included++;
        }
    }

    // Scoped rebuild: re-observe ONLY the subtree under rootRef.
    // The snapshot keeps its Generation, so refs elsewhere stay valid
    // and the drill-down returns fresh w<gen>e<new> refs appended after
    // the existing element indices.
    public bool Scope(RawNode newSubtree, string rootRef, out string error) {
        error = null;
        SnapNode root;
        if (newSubtree == null) { error = "empty_subtree"; return false; }
        if (!TryResolve(rootRef, out root, out error)) return false;
        string adoptedParent = root.ParentRef;

        // Drop the old subtree (root + descendants) via the ParentRef chain.
        var drop = new HashSet<string> { root.Ref };
        bool grew = true;
        while (grew) {
            grew = false;
            foreach (var n in Nodes)
                if (!drop.Contains(n.Ref) && drop.Contains(n.ParentRef)) {
                    drop.Add(n.Ref); grew = true;
                }
        }
        Nodes.RemoveAll(n => drop.Contains(n.Ref));

        // Re-emit the subtree with the SAME generation but fresh element
        // indices appended after the survivors. Internal parent refs are
        // remapped old->new; the subtree root adopts the dropped node's
        // parent so it stays attached to the same position.
        var sub = Build(newSubtree, Budget, Generation);
        var oldToNew = new Dictionary<string, string>();
        int baseIndex = nextIndex;
        for (int i = 0; i < sub.Nodes.Count; i++)
            oldToNew[sub.Nodes[i].Ref] = "w" + Generation + "e" + (baseIndex + i);
        for (int i = 0; i < sub.Nodes.Count; i++) {
            var n = sub.Nodes[i];
            var oldRef = n.Ref;
            n.Ref = oldToNew[oldRef];
            if (n.ParentRef == "")
                n.ParentRef = i == 0 ? adoptedParent : "";
            else {
                string mapped;
                n.ParentRef = oldToNew.TryGetValue(n.ParentRef, out mapped)
                    ? mapped : "";
            }
            Nodes.Add(n);
        }
        nextIndex = baseIndex + sub.Nodes.Count;
        Partial = Partial || sub.Partial;
        return true;
    }

    // Diff against a previous snapshot of the same generation family.
    // Refs are the identity: same ref + different signature = changed.
    public SnapshotDiff Diff(Snapshot prev) {
        var diff = new SnapshotDiff();
        if (prev == null) { diff.Added.AddRange(Nodes); return diff; }
        var prevByRef = new Dictionary<string, SnapNode>();
        foreach (var n in prev.Nodes) prevByRef[n.Ref] = n;
        var curRefs = new HashSet<string>();
        foreach (var n in Nodes) {
            curRefs.Add(n.Ref);
            SnapNode old;
            if (!prevByRef.TryGetValue(n.Ref, out old)) diff.Added.Add(n);
            else if (old.Signature() != n.Signature()) diff.Changed.Add(n);
        }
        foreach (var n in prev.Nodes)
            if (!curRefs.Contains(n.Ref)) diff.Removed.Add(n);
        return diff;
    }
}
