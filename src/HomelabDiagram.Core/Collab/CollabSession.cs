using System.Collections.Immutable;
using HomelabDiagram.Core.Commands;
using HomelabDiagram.Core.Model;

namespace HomelabDiagram.Core.Collab;

public enum SyncKind
{
    /// <summary>The server applied one of our changes.</summary>
    Acknowledged,
    /// <summary>Somebody else's change came in.</summary>
    Remote,
    /// <summary>We are out of step with the room (a gap in the numbers, or a change we can't apply): ask for a new snapshot.</summary>
    Desync,
}

/// <param name="Errors">Changes of ours that no longer fit after what came in (the server will refuse them too), with the reason.</param>
public sealed record SyncResult(SyncKind Kind, ImmutableList<string> Errors);

/// <summary>
/// An editor's side of a shared diagram. It keeps the project as the server has it (<see cref="Confirmed"/>, up to change number
/// <see cref="Rev"/>) and the changes sent but not yet confirmed; <see cref="Current"/> is the confirmed project with those on
/// top, what the editor shows, so an edit is visible at once. When somebody else's change arrives it goes under ours: the
/// confirmed project takes it and our pending changes are applied again on top. Because the server numbers every change, all
/// editors apply the same changes in the same order, and their confirmed projects are the same.
/// <para>
/// Undo is per editor: every change we make records the <see cref="RestorePatch"/> that takes back just that change
/// (<see cref="ProjectDiff"/>). Undoing sends that patch like any other change. It refuses when somebody else has changed the same
/// thing since, rather than overwriting it.
/// </para>
/// </summary>
public sealed class CollabSession(string clientId, int undoLimit = 200)
{
    private sealed record PendingOp(string OpId, Command Command);
    private sealed record Step(string OpId, RestorePatch Patch);

    private readonly List<PendingOp> _pending = [];
    private readonly LinkedList<Step> _undo = new();
    private readonly Stack<Step> _redo = new();
    private int _opCounter;

    public string ClientId { get; } = clientId;
    public Project Confirmed { get; private set; } = new();
    public Project Current { get; private set; } = new();
    public long Rev { get; private set; }
    public int PendingCount => _pending.Count;
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string? UndoLabel => _undo.Last?.Value.Patch.Name;
    public string? RedoLabel => _redo.Count > 0 ? _redo.Peek().Patch.Name : null;

    /// <summary>Start from the room's diagram (joining, or after a <see cref="SyncKind.Desync"/>); what was pending and the undo steps are dropped.</summary>
    public void Reset(Project project, long rev)
    {
        Confirmed = Current = project;
        Rev = rev;
        _pending.Clear();
        _undo.Clear();
        _redo.Clear();
    }

    /// <summary>
    /// Make a change here at once and return what to send the server; null with <paramref name="error"/> when it doesn't fit
    /// the diagram as it is. <paramref name="record"/> false: not an undo step (a change that isn't the user's own).
    /// </summary>
    public CollabOp? Submit(Command command, out string? error, bool record = true)
    {
        var before = Current;
        var r = command.Apply(before);
        if (!r.Ok)
        {
            error = r.Error;
            return null;
        }
        error = null;
        var after = r.Project!;
        if (ReferenceEquals(after, before)) return null;
        var op = Enqueue(command, after);
        if (record && ProjectDiff.Inverse(before, after, command.Label) is { } inverse)
        {
            _undo.AddLast(new Step(op.OpId, inverse));
            if (_undo.Count > undoLimit) _undo.RemoveFirst();
            _redo.Clear();
        }
        return op;
    }

    /// <summary>Take back our latest change that is still undone-able; null with an error when somebody else has changed it since.</summary>
    public CollabOp? Undo(out string? error) => Replay(redo: false, out error);

    public CollabOp? Redo(out string? error) => Replay(redo: true, out error);

    private CollabOp? Replay(bool redo, out string? error)
    {
        error = null;
        Step step;
        if (redo)
        {
            if (_redo.Count == 0) return null;
            step = _redo.Pop();
        }
        else
        {
            if (_undo.Last is not { } last) return null;
            step = last.Value;
            _undo.RemoveLast();
        }
        var before = Current;
        var r = step.Patch.Apply(before);
        if (!r.Ok)
        {
            error = r.Error;
            return null;
        }
        var after = r.Project!;
        var op = Enqueue(step.Patch, after);
        // the way back: what this patch did, as a patch of its own
        if (ProjectDiff.Inverse(before, after, step.Patch.Name) is { } inverse)
        {
            var back = new Step(op.OpId, inverse);
            if (redo)
            {
                _undo.AddLast(back);
            }
            else
            {
                _redo.Push(back);
            }
        }
        return op;
    }

    private CollabOp Enqueue(Command command, Project after)
    {
        var opId = $"{ClientId}-{++_opCounter}";
        _pending.Add(new PendingOp(opId, command));
        Current = after;
        return new CollabOp { OpId = opId, Command = ProjectJson.Serialize(command) };
    }

    /// <summary>The server applied a change (ours: our confirmation; somebody else's: it goes under our pending ones).</summary>
    public SyncResult OnApplied(CollabApplied a)
    {
        if (a.Rev <= Rev) return new SyncResult(SyncKind.Remote, []);   // already have it (seen twice)
        if (a.Rev != Rev + 1) return new SyncResult(SyncKind.Desync, []);
        Command command;
        try
        {
            command = ProjectJson.DeserializeCommand(a.Command);
        }
        catch (System.Text.Json.JsonException)
        {
            return new SyncResult(SyncKind.Desync, []);
        }
        var r = command.Apply(Confirmed);
        if (!r.Ok) return new SyncResult(SyncKind.Desync, []);
        Confirmed = r.Project!;
        Rev = a.Rev;

        var mine = a.ClientId == ClientId && _pending.FindIndex(p => p.OpId == a.OpId) is >= 0;
        if (mine) _pending.RemoveAt(_pending.FindIndex(p => p.OpId == a.OpId));
        var errors = Rebuild();
        return new SyncResult(mine ? SyncKind.Acknowledged : SyncKind.Remote, errors);
    }

    /// <summary>The server could not apply one of our changes: it is taken out, the editor shows the diagram without it.</summary>
    public SyncResult OnRejected(CollabRejected rejected)
    {
        var errors = ImmutableList.Create(rejected.Error);
        if (_pending.FindIndex(p => p.OpId == rejected.OpId) is var i and >= 0)
        {
            _pending.RemoveAt(i);
            DropSteps(rejected.OpId);
        }
        return new SyncResult(SyncKind.Acknowledged, errors.AddRange(Rebuild()));
    }

    /// <summary>Current = confirmed + the pending changes again; a pending change that no longer fits is dropped.</summary>
    private ImmutableList<string> Rebuild()
    {
        var errors = ImmutableList<string>.Empty;
        var p = Confirmed;
        for (var i = 0; i < _pending.Count;)
        {
            var r = _pending[i].Command.Apply(p);
            if (r.Ok)
            {
                p = r.Project!;
                i++;
            }
            else
            {
                errors = errors.Add(r.Error!);
                DropSteps(_pending[i].OpId);
                _pending.RemoveAt(i);
            }
        }
        Current = p;
        return errors;
    }

    private void DropSteps(string opId)
    {
        for (var n = _undo.First; n is not null;)
        {
            var next = n.Next;
            if (n.Value.OpId == opId) _undo.Remove(n);
            n = next;
        }
        var keep = _redo.Reverse().Where(s => s.OpId != opId).ToList();
        if (keep.Count == _redo.Count) return;
        _redo.Clear();
        foreach (var s in keep) _redo.Push(s);
    }
}
