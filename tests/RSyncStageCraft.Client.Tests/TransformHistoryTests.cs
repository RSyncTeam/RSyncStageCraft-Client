using System.Numerics;
using RSyncStageCraft.Core.Connection;
using RSyncStageCraft.Core.Furniture;
using RSyncStageCraft.Core.Protocol;
using RSyncStageCraft.Core.Receiver;
using RSyncStageCraft.Core.Receiver.Ports;

namespace RSyncStageCraft.Tests;

/// <summary>UI 3 r1: the session-only transform history (pure; it never sends).</summary>
public sealed class TransformHistoryTests
{
    private static readonly RscObjectId Chair = new(Guid.NewGuid());

    private static FurnitureState At(long revision, float x, byte stain = 0, RscObjectId? id = null) =>
        new(id ?? Chair, new ObjectRevision(revision), new RscUserId("a"), TestLocations.SharedScene,
            "furniture:indoor:6000", new Vector3State(x, 0, 0), new RotationState(0, 0, 0, 1))
        { Location = TestLocations.Default, Stain = stain };

    private static TransformReceipt Receipt(TransformHistory history, EditOrigin origin,
        AuthoritativeObjectState basis, AuthoritativeObjectState result) =>
        new(origin, history.Generation, basis, result);

    // A (x 0, r1) -> B (x 1, r2) -> C (x 2, r3).
    private static TransformHistory TwoEdits()
    {
        var history = new TransformHistory();
        Assert.True(history.Record(Receipt(history, EditOrigin.Edit, At(1, 0), At(2, 1))));
        Assert.True(history.Record(Receipt(history, EditOrigin.Edit, At(2, 1), At(3, 2))));
        Assert.Equal((2, 0), history.Steps(Chair));
        return history;
    }

    private static ObjectTransform Undo(TransformHistory history, FurnitureState current, FurnitureState confirmed)
    {
        Assert.True(history.TryBegin(EditOrigin.Undo, current, out var target));
        Assert.True(history.Record(Receipt(history, EditOrigin.Undo, current, confirmed)));
        return target;
    }

    private static ObjectTransform Redo(TransformHistory history, FurnitureState current, FurnitureState confirmed)
    {
        Assert.True(history.TryBegin(EditOrigin.Redo, current, out var target));
        Assert.True(history.Record(Receipt(history, EditOrigin.Redo, current, confirmed)));
        return target;
    }

    [Fact]
    public void TwoConsecutiveUndosEachMoveTheExpectedHeadToTheNewRevision()
    {
        var history = TwoEdits();
        Assert.Equal(new HistoryOffer(true, false), history.Offer(At(3, 2)));

        // C -> B confirmed at r4: the B -> A step is still eligible at the new head r4.
        Assert.Equal(1f, Undo(history, At(3, 2), At(4, 1)).Position.X);
        Assert.Equal(new HistoryOffer(true, true), history.Offer(At(4, 1)));
        // The B entry's original revision (r2) is not required.
        Assert.Equal(default(HistoryOffer), history.Offer(At(2, 1)));

        Assert.Equal(0f, Undo(history, At(4, 1), At(5, 0)).Position.X);
        Assert.Equal((0, 2), history.Steps(Chair));
        Assert.Equal(new HistoryOffer(false, true), history.Offer(At(5, 0)));
    }

    [Fact]
    public void TwoConsecutiveRedosReturnToTheLastEdit()
    {
        var history = TwoEdits();
        Undo(history, At(3, 2), At(4, 1));
        Undo(history, At(4, 1), At(5, 0));

        Assert.Equal(1f, Redo(history, At(5, 0), At(6, 1)).Position.X);
        Assert.Equal(new HistoryOffer(true, true), history.Offer(At(6, 1)));
        Assert.Equal(2f, Redo(history, At(6, 1), At(7, 2)).Position.X);
        Assert.Equal((2, 0), history.Steps(Chair));
        Assert.Equal(new HistoryOffer(true, false), history.Offer(At(7, 2)));
    }

    [Fact]
    public void ANewEditAfterAnUndoClearsRedo()
    {
        var history = TwoEdits();
        Undo(history, At(3, 2), At(4, 1));
        Assert.Equal((1, 1), history.Steps(Chair));

        Assert.True(history.Record(Receipt(history, EditOrigin.Edit, At(4, 1), At(5, 7))));
        Assert.Equal((2, 0), history.Steps(Chair));
        Assert.Equal(new HistoryOffer(true, false), history.Offer(At(5, 7)));
    }

    [Theory]
    [InlineData("newer")]
    [InlineData("moved")]
    [InlineData("gone")]
    public void AnExternalChangeDropsTheHistoryWithoutAnything(string change)
    {
        var history = TwoEdits();
        FurnitureState? current = change switch
        {
            "newer" => At(4, 2),
            "moved" => At(3, 9),
            _ => null,
        };

        history.Observe(_ => current, busy: false);

        Assert.Equal((0, 0), history.Steps(Chair));
        Assert.Equal(0, history.Count);
        if (current is not null)
        {
            Assert.Equal(default(HistoryOffer), history.Offer(current));
            Assert.Equal(TransformHistory.StaleText, history.NoticeFor(Chair));
            Assert.False(history.TryBegin(EditOrigin.Undo, current, out _));
        }
    }

    [Fact]
    public void BeforeTheNewerStateArrivesTheHistoryIsKeptButNotOffered()
    {
        var history = TwoEdits();

        // The completion said r3; the receiver still shows r2.
        history.Observe(_ => At(2, 1), busy: false);
        Assert.Equal((2, 0), history.Steps(Chair));
        Assert.Equal(default(HistoryOffer), history.Offer(At(2, 1)));
        Assert.False(history.TryBegin(EditOrigin.Undo, At(2, 1), out _));

        // While an own operation is in flight nothing is judged.
        history.Observe(_ => At(9, 9), busy: true);
        Assert.Equal((2, 0), history.Steps(Chair));
        Assert.Equal(new HistoryOffer(true, false), history.Offer(At(3, 2)));
    }

    [Fact]
    public void AnOwnConfirmedDyeOrLightValueRebasesTheHistory()
    {
        var history = TwoEdits();

        // A dye at r4 (same transform): no step, the head moves to r4.
        Assert.True(history.Record(Receipt(history, EditOrigin.Edit, At(3, 2), At(4, 2, stain: 5))));
        Assert.Equal((2, 0), history.Steps(Chair));
        Assert.Equal(new HistoryOffer(true, false), history.Offer(At(4, 2, stain: 5)));
        Assert.True(history.TryBegin(EditOrigin.Undo, At(4, 2, stain: 5), out var target));
        Assert.Equal(1f, target.Position.X);

        // From a basis history did not expect, it drops the history instead.
        var other = TwoEdits();
        Assert.True(other.Record(Receipt(other, EditOrigin.Edit, At(5, 2), At(6, 2, stain: 5))));
        Assert.Equal((0, 0), other.Steps(Chair));
    }

    [Fact]
    public void AnUndoWhoseCompletionIsNotTheStepDropsTheHistory()
    {
        var history = TwoEdits();
        Assert.True(history.TryBegin(EditOrigin.Undo, At(3, 2), out _));

        Assert.True(history.Record(Receipt(history, EditOrigin.Undo, At(3, 2), At(4, 9))));
        Assert.Equal((0, 0), history.Steps(Chair));
        Assert.Equal(TransformHistory.StaleText, history.NoticeFor(Chair));
    }

    [Fact]
    public void AnUndoThatEndsWithoutItsCompletionDropsTheHistoryAndOneNotSentKeepsIt()
    {
        var history = TwoEdits();

        // Refused by the apply call itself: nothing was sent, nothing changes.
        Assert.True(history.TryBegin(EditOrigin.Undo, At(3, 2), out _));
        Assert.False(history.TryBegin(EditOrigin.Redo, At(3, 2), out _));
        history.NotSent();
        history.Observe(_ => At(3, 2), busy: false);
        Assert.Equal((2, 0), history.Steps(Chair));

        // Sent, then the controller went idle with no completion (rejected or not delivered).
        Assert.True(history.TryBegin(EditOrigin.Undo, At(3, 2), out _));
        history.Observe(_ => At(3, 2), busy: true);
        Assert.Equal((2, 0), history.Steps(Chair));
        history.Observe(_ => At(3, 2), busy: false);
        Assert.Equal((0, 0), history.Steps(Chair));
        Assert.Equal(TransformHistory.StaleText, history.NoticeFor(Chair));
    }

    [Fact]
    public void StepsAndObjectsAreBounded()
    {
        var history = new TransformHistory();
        for (var step = 1; step <= TransformHistory.MaximumSteps + 1; step++)
            Assert.True(history.Record(Receipt(history, EditOrigin.Edit, At(step, step - 1), At(step + 1, step))));
        Assert.Equal((TransformHistory.MaximumSteps, 0), history.Steps(Chair));

        var first = new RscObjectId(Guid.NewGuid());
        Assert.True(history.Record(Receipt(history, EditOrigin.Edit, At(1, 0, id: first), At(2, 1, id: first))));
        for (var index = 0; index < TransformHistory.MaximumObjects; index++)
        {
            var id = new RscObjectId(Guid.NewGuid());
            Assert.True(history.Record(Receipt(history, EditOrigin.Edit, At(1, 0, id: id), At(2, 1, id: id))));
        }
        Assert.Equal(TransformHistory.MaximumObjects, history.Count);
        // The least recently recorded go first: the chair, then the first item.
        Assert.Equal((0, 0), history.Steps(Chair));
        Assert.Equal((0, 0), history.Steps(first));
    }

    [Theory]
    [InlineData("session")]
    [InlineData("disconnect")]
    [InlineData("scene")]
    [InlineData("unload")]
    public void ASceneConnectionOrSessionChangeOrUnloadClearsEverything(string change)
    {
        var history = new TransformHistory();
        history.ObserveContext(1, TestLocations.Default);
        Assert.True(history.Record(Receipt(history, EditOrigin.Edit, At(1, 0), At(2, 1))));
        var before = history.Generation;

        switch (change)
        {
            case "session":
                history.ObserveContext(2, TestLocations.Default);
                break;
            case "disconnect":
                history.ObserveContext(0, TestLocations.Default);
                break;
            case "scene":
                history.ObserveContext(1, new SceneLocation(129, null));
                break;
            default:
                history.Clear();
                break;
        }

        Assert.Equal(0, history.Count);
        Assert.NotEqual(before, history.Generation);
        // A late completion of an operation begun before the clear never repopulates it.
        Assert.False(history.Record(new TransformReceipt(EditOrigin.Edit, before, At(2, 1), At(3, 2))));
        Assert.Equal(0, history.Count);
    }

    [Fact]
    public void AnUnchangedContextKeepsTheHistory()
    {
        var history = new TransformHistory();
        history.ObserveContext(1, TestLocations.Default);
        Assert.True(history.Record(Receipt(history, EditOrigin.Edit, At(1, 0), At(2, 1))));
        history.ObserveContext(1, TestLocations.Default);
        Assert.Equal((1, 0), history.Steps(Chair));
    }
}

/// <summary>UI 3 r1: cancellation before commit for apply-on-release (pure; it never sends).</summary>
public sealed class EditCommitSessionTests
{
    private static readonly EditContext Here = new(new RscObjectId(Guid.NewGuid()), TestLocations.Default, 1, 1, new ObjectRevision(3));

    private static EditSignals Typing => new(Changed: true, Escape: false, Interacting: true, Hovering: true);
    private static EditSignals Idle => new(Changed: false, Escape: false, Interacting: false, Hovering: false);

    [Fact]
    public void EscapeCancelsAndNothingIsCommitted()
    {
        var session = new EditCommitSession();
        Assert.Equal(EditDecision.None, session.Step(Here, Typing));

        // Escape in the same frame the field deactivated, with a change reported.
        Assert.Equal(EditDecision.Discard, session.Step(Here, new EditSignals(true, true, false, false)));
        Assert.False(session.IsOpen);
        Assert.Equal(EditDecision.None, session.Step(Here, Idle));
    }

    [Fact]
    public void ASelectionChangeCancelsEvenWhenTheSameFrameLooksFinished()
    {
        var session = new EditCommitSession();
        session.Step(Here, Typing);

        var other = Here with { ObjectId = new RscObjectId(Guid.NewGuid()) };
        Assert.Equal(EditDecision.Discard, session.Step(other, new EditSignals(true, false, false, false)));
        Assert.Equal(EditDecision.None, session.Step(other, Idle));
    }

    [Theory]
    [InlineData("scene")]
    [InlineData("disconnect")]
    [InlineData("session")]
    [InlineData("history")]
    [InlineData("revision")]
    [InlineData("deselect")]
    public void AnyContextChangeObservedWhileHiddenCancels(string change)
    {
        var session = new EditCommitSession();
        session.Step(Here, Typing);

        EditContext? current = change switch
        {
            "scene" => Here with { Scene = new SceneLocation(129, null) },
            "disconnect" => null,
            "session" => Here with { Session = 2 },
            "history" => Here with { Generation = 2 },
            "revision" => Here with { Revision = new ObjectRevision(4) },
            _ => null,
        };

        Assert.True(session.Observe(current));
        Assert.False(session.IsOpen);
        // Back in the original context, nothing is left to commit.
        Assert.Equal(EditDecision.None, session.Step(Here, Idle));
    }

    [Fact]
    public void UnloadDropsAnOpenEdit()
    {
        var session = new EditCommitSession();
        session.Step(Here, Typing);
        session.Close();
        Assert.False(session.IsOpen);
        Assert.Equal(EditDecision.None, session.Step(Here, Idle));
    }

    [Fact]
    public void AnUnchangedContextIsNotACancellation()
    {
        var session = new EditCommitSession();
        session.Step(Here, Typing);
        Assert.False(session.Observe(Here));
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void AFinishedEditCommitsExactlyOnce()
    {
        var session = new EditCommitSession();
        Assert.Equal(EditDecision.None, session.Step(Here, Typing));
        Assert.Equal(EditDecision.None, session.Step(Here, Typing with { Changed = false }));
        Assert.Equal(EditDecision.Commit, session.Step(Here, Idle));
        Assert.Equal(EditDecision.None, session.Step(Here, Idle));
    }

    [Fact]
    public void AWheelEditCommitsOnceThePointerLeaves()
    {
        var session = new EditCommitSession();
        var notch = new EditSignals(Changed: true, Escape: false, Interacting: false, Hovering: true);
        Assert.Equal(EditDecision.None, session.Step(Here, notch));
        Assert.Equal(EditDecision.None, session.Step(Here, notch));
        Assert.Equal(EditDecision.None, session.Step(Here, notch with { Changed = false }));
        Assert.Equal(EditDecision.Commit, session.Step(Here, Idle));
        Assert.Equal(EditDecision.None, session.Step(Here, Idle));
    }

    [Fact]
    public void NothingOpensWithoutAChange()
    {
        var session = new EditCommitSession();
        Assert.Equal(EditDecision.None, session.Step(Here, Idle));
        Assert.Equal(EditDecision.None, session.Step(Here, Typing with { Changed = false }));
        Assert.False(session.IsOpen);
    }
}

/// <summary>
/// UI 3 r1: the controllers raise a receipt only for the server's completion
/// of exactly the update they sent, for every apply path, in the session and
/// history generation the operation began in.
/// </summary>
public sealed class FurnitureGizmoReceiptTests
{
    private static readonly FurnitureCatalogRow Stool = new(FurnitureSource.Indoor, 6000, 12, "Wooden Stool");
    private static readonly ReceiverSessionKey Session = new(1, 1, 1);

    [Fact]
    public void AReleasedDragRaisesOneReceiptAndRecordsOneStep()
    {
        var fixture = new Fixture();
        var state = fixture.SpawnFurniture(new Vector3State(1, 0, 1));
        fixture.Gizmo.BeginDrag(state);
        fixture.Gizmo.Drag(new Vector3(4, 0, 1), Quaternion.Identity);
        fixture.Gizmo.EndDrag();
        fixture.Gizmo.Pump();
        Assert.Single(fixture.Sent);

        fixture.Accept(state with { Revision = new(2), Position = new(4, 0, 1) });
        fixture.Gizmo.Pump();

        var receipt = Assert.Single(fixture.Receipts);
        Assert.Equal(EditOrigin.Edit, receipt.Origin);
        Assert.Equal(state, receipt.Basis);
        Assert.Equal((1, 0), fixture.History.Steps(state.ObjectId));
    }

    [Fact]
    public void TypedFieldsAndMoveToMeRaiseReceiptsWithoutADrag()
    {
        // Typed furniture fields and furniture Move to me: ApplyTransform, never a drag's setup.
        var fixture = new Fixture();
        var state = fixture.SpawnFurniture(new Vector3State(1, 0, 1));
        Assert.True(fixture.Gizmo.ApplyTransform(state, new Vector3(3, 0, 1), Quaternion.Identity));
        fixture.Gizmo.Pump();
        fixture.Accept(state with { Revision = new(2), Position = new(3, 0, 1) });
        fixture.Gizmo.Pump();
        Assert.Equal(EditOrigin.Edit, Assert.Single(fixture.Receipts).Origin);
        Assert.Equal((1, 0), fixture.History.Steps(state.ObjectId));

        // A creature's typed fields and Move to me: ApplyActor.
        var actor = new ActorState(new(Guid.NewGuid()), new(1), new("a"), TestLocations.SharedScene,
            4242, new(1, 2, 3), 0, 1, ActorControlState.Default) { Location = TestLocations.Default };
        var actors = new Fixture();
        actors.Gizmo.Select(actor.ObjectId);
        Assert.True(actors.Gizmo.ApplyActor(actor, new ActorTransformPatch(new(5, 2, 3), null, null)));
        actors.Gizmo.Pump();
        actors.Accept(actor with { Revision = new(2), Position = new(5, 2, 3) });
        actors.Gizmo.Pump();
        Assert.Single(actors.Receipts);
        Assert.Equal((1, 0), actors.History.Steps(actor.ObjectId));
    }

    [Fact]
    public void ALightPositionChangeThenABrightnessChangeThenUndoKeepsTheBrightness()
    {
        var fixture = new Fixture();
        var light = fixture.Light(new Vector3State(0, 0, 0));

        // Light Move to me or its typed position: one step.
        Assert.True(fixture.Gizmo.ApplyLight(light, Position(1)));
        fixture.Gizmo.Pump();
        var moved = light with { Revision = new(2), Position = new(1, 0, 0) };
        fixture.Accept(moved);
        fixture.Show(moved);
        fixture.Gizmo.Pump();
        Assert.Equal(FurnitureGizmoPhase.Idle, fixture.Gizmo.View.Phase);
        Assert.Equal((1, 0), fixture.History.Steps(light.ObjectId));

        // A brightness change: not undoable, it rebases the history.
        Assert.True(fixture.Gizmo.ApplyLight(moved, new LightPointPatch(null, null, 3f, null)));
        fixture.Gizmo.Pump();
        var brighter = moved with { Revision = new(3), Intensity = 3f };
        fixture.Accept(brighter);
        fixture.Show(brighter);
        fixture.Gizmo.Pump();
        Assert.Equal((1, 0), fixture.History.Steps(light.ObjectId));
        Assert.Equal(new HistoryOffer(true, false), fixture.History.Offer(brighter));

        // Undo sends the position only, from the current state: the brightness is kept.
        Assert.True(fixture.History.TryBegin(EditOrigin.Undo, brighter, out var target));
        Assert.True(fixture.Gizmo.ApplyLight(brighter, Position(target.Position.X), EditOrigin.Undo));
        fixture.Gizmo.Pump();
        var update = Assert.IsType<UpdateObjectRequest>(fixture.Sent[^1]);
        Assert.Equal(brighter.Revision, update.BaseRevision);
        var patch = Assert.IsType<LightPointPatch>(update.Patch);
        Assert.Equal(new Vector3State(0, 0, 0), patch.Position);
        Assert.Null(patch.Color);
        Assert.Null(patch.Intensity);
        Assert.Null(patch.Range);

        fixture.Accept(brighter with { Revision = new(4), Position = new(0, 0, 0) });
        fixture.Gizmo.Pump();
        Assert.Equal(EditOrigin.Undo, fixture.Receipts[^1].Origin);
        Assert.Equal((0, 1), fixture.History.Steps(light.ObjectId));
    }

    [Fact]
    public void AFurnitureDyeThenUndoKeepsTheDye()
    {
        var fixture = new Fixture();
        var state = fixture.SpawnFurniture(new Vector3State(1, 0, 1));
        Assert.True(fixture.Gizmo.ApplyTransform(state, new Vector3(3, 0, 1), Quaternion.Identity));
        fixture.Gizmo.Pump();
        var moved = state with { Revision = new(2), Position = new(3, 0, 1) };
        fixture.Accept(moved);
        fixture.Show(moved);
        fixture.Gizmo.Pump();
        Assert.Equal(FurnitureGizmoPhase.Idle, fixture.Gizmo.View.Phase);

        Assert.True(fixture.Gizmo.ApplyStain(moved, 5));
        fixture.Gizmo.Pump();
        var dyed = moved with { Revision = new(3), Stain = 5 };
        fixture.Accept(dyed);
        // The dyed state arrives (a dye is redrawn by the receiver, not by this preview host).
        fixture.Show(dyed, drawn: false);
        fixture.Gizmo.Pump();
        Assert.Equal(FurnitureGizmoPhase.Idle, fixture.Gizmo.View.Phase);
        // The dye is not undoable: it rebased the history, which is still offered.
        Assert.Equal((1, 0), fixture.History.Steps(state.ObjectId));
        Assert.Equal(new HistoryOffer(true, false), fixture.History.Offer(dyed));

        // Undo is a transform update from the dyed state: its patch has no dye in it.
        Assert.True(fixture.History.TryBegin(EditOrigin.Undo, dyed, out var target));
        var sent = new List<UpdateObjectRequest>();
        var editor = new FurnitureEditor((request, _) =>
        {
            sent.Add(Assert.IsType<UpdateObjectRequest>(request));
            return Task.FromResult(new ServerCommandResult(ServerCommandStatus.NotConnected));
        });
        _ = editor.SetPlacementAsync(dyed, target.Position, target.Rotation);
        var update = Assert.Single(sent);
        Assert.Equal(dyed.Revision, update.BaseRevision);
        var patch = Assert.IsType<FurnitureTransformPatch>(update.Patch);
        Assert.Equal(new Vector3State(1, 0, 1), patch.Position);

        // Its completion keeps the dye and moves the step to Redo.
        Assert.True(fixture.History.Record(new TransformReceipt(EditOrigin.Undo, fixture.History.Generation, dyed,
            dyed with { Revision = new(4), Position = new(1, 0, 1) })));
        Assert.Equal((0, 1), fixture.History.Steps(state.ObjectId));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("refused")]
    [InlineData("not-connected")]
    [InlineData("faulted")]
    [InlineData("other-object")]
    [InlineData("same-revision")]
    [InlineData("delete")]
    public void NoReceiptUnlessTheCompletionIsThisUpdate(string outcome)
    {
        var fixture = new Fixture();
        var light = fixture.Light(new Vector3State(0, 0, 0));
        Assert.True(fixture.Gizmo.ApplyLight(light, Position(1)));
        fixture.Gizmo.Pump();
        // The object already shows a newer revision: that alone is never a receipt.
        fixture.Show(light with { Revision = new(2), Position = new(7, 0, 0) });

        switch (outcome)
        {
            case "stale":
                fixture.Reply(new ServerCommandResult(ServerCommandStatus.Rejected, RejectReason: ProtocolRejectReason.StaleRevision));
                break;
            case "refused":
                fixture.Reply(new ServerCommandResult(ServerCommandStatus.Rejected));
                break;
            case "not-connected":
                fixture.Reply(new ServerCommandResult(ServerCommandStatus.NotConnected));
                break;
            case "faulted":
                fixture.Fail(new InvalidOperationException("transport"));
                break;
            case "other-object":
                fixture.Accept(light with { ObjectId = new(Guid.NewGuid()), Revision = new(2), Position = new(1, 0, 0) });
                break;
            case "same-revision":
                fixture.Reply(new ServerCommandResult(ServerCommandStatus.Completed, new ObjectMutationCompletion(
                    Guid.NewGuid(), ObjectMutationCompletionKind.Create, false, new ServerSequence(2), light, null)));
                break;
            default:
                fixture.Reply(new ServerCommandResult(ServerCommandStatus.Completed, new ObjectMutationCompletion(
                    Guid.NewGuid(), ObjectMutationCompletionKind.Delete, false, new ServerSequence(2), null,
                    new ObjectTombstone(light.ObjectId, RscObjectKind.Light, new ObjectRevision(2)))));
                break;
        }
        fixture.Gizmo.Pump();
        fixture.Gizmo.Pump();

        Assert.Empty(fixture.Receipts);
        Assert.Equal(0, fixture.History.Count);
    }

    [Fact]
    public void ACancelledOrUnmovedDragSendsNothingAndRaisesNothing()
    {
        var fixture = new Fixture();
        var state = fixture.SpawnFurniture(new Vector3State(1, 0, 1));
        fixture.Gizmo.BeginDrag(state);
        fixture.Gizmo.Drag(new Vector3(4, 0, 1), Quaternion.Identity);
        fixture.Gizmo.Pump();
        fixture.Gizmo.Cancel("hidden");
        fixture.Gizmo.Pump();

        fixture.Gizmo.BeginDrag(state);
        fixture.Gizmo.EndDrag();
        fixture.Gizmo.Pump();

        Assert.Empty(fixture.Sent);
        Assert.Empty(fixture.Receipts);
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("session")]
    public void ALateCompletionAfterAClearOrSessionChangeAddsNoHistory(string change)
    {
        var fixture = new Fixture();
        var light = fixture.Light(new Vector3State(0, 0, 0));
        Assert.True(fixture.Gizmo.ApplyLight(light, Position(1)));
        fixture.Gizmo.Pump();

        if (change == "clear")
            fixture.History.Clear();
        else
            fixture.Serial = 2;
        fixture.Accept(light with { Revision = new(2), Position = new(1, 0, 0) });
        fixture.Gizmo.Pump();

        Assert.Equal(0, fixture.History.Count);
        if (change == "session")
            Assert.Empty(fixture.Receipts);
    }

    [Fact]
    public void AnOperationBegunWhileNotConnectedRaisesNothing()
    {
        var fixture = new Fixture { Serial = 0 };
        var light = fixture.Light(new Vector3State(0, 0, 0));
        Assert.True(fixture.Gizmo.ApplyLight(light, Position(1)));
        fixture.Gizmo.Pump();
        fixture.Serial = 1;
        fixture.Accept(light with { Revision = new(2), Position = new(1, 0, 0) });
        fixture.Gizmo.Pump();
        Assert.Empty(fixture.Receipts);
    }

    [Fact]
    public void AnExternalChangeDropsTheHistoryAndSendsNothing()
    {
        var fixture = new Fixture();
        var light = fixture.Light(new Vector3State(0, 0, 0));
        Assert.True(fixture.Gizmo.ApplyLight(light, Position(1)));
        fixture.Gizmo.Pump();
        var moved = light with { Revision = new(2), Position = new(1, 0, 0) };
        fixture.Accept(moved);
        fixture.Show(moved);
        fixture.Gizmo.Pump();
        var sent = fixture.Sent.Count;
        Assert.Equal((1, 0), fixture.History.Steps(light.ObjectId));

        fixture.Show(moved with { Revision = new(3), Position = new(9, 0, 0) });
        fixture.History.Observe(fixture.Current, busy: !fixture.Gizmo.View.CanEdit);
        fixture.Gizmo.Pump();

        Assert.Equal(0, fixture.History.Count);
        Assert.Equal(sent, fixture.Sent.Count);
    }

    private static LightPointPatch Position(float x) => new(new Vector3State(x, 0, 0), null, null, null);

    private sealed class Fixture
    {
        private readonly Dictionary<RscObjectId, AuthoritativeObjectState> shown = new();
        private readonly Dictionary<RscObjectId, LocalObjectInstanceHandle> handles = new();
        private TaskCompletionSource<ServerCommandResult>? reply;

        internal Fixture()
        {
            var assets = new FakeFurnitureAssets();
            assets.AddSingleModel(Stool);
            Host = new FurnitureLocalObjectHost(
                new FurnitureSupportResolver(new FurnitureCatalog([Stool]), assets), Backend);
            var editor = new FurnitureEditor((request, _) =>
            {
                Sent.Add(request);
                reply = new TaskCompletionSource<ServerCommandResult>();
                return reply.Task;
            });
            Gizmo = new FurnitureGizmoController(Host, editor, () => Serial, Current, () => History.Generation);
            Gizmo.Confirmed = receipt =>
            {
                Receipts.Add(receipt);
                History.Record(receipt);
            };
        }

        internal FakeFurnitureBackend Backend { get; } = new();
        internal FurnitureLocalObjectHost Host { get; }
        internal FurnitureGizmoController Gizmo { get; }
        internal TransformHistory History { get; } = new();
        internal List<object> Sent { get; } = new();
        internal List<TransformReceipt> Receipts { get; } = new();
        internal long Serial { get; set; } = 1;

        internal AuthoritativeObjectState? Current(RscObjectId id) => shown.GetValueOrDefault(id);

        internal FurnitureState SpawnFurniture(Vector3State position)
        {
            var state = new FurnitureState(new RscObjectId(Guid.NewGuid()), new ObjectRevision(1), new RscUserId("a"),
                TestLocations.SharedScene, Stool.Identity, position, new RotationState(0, 0, 0, 1)) { Location = TestLocations.Default };
            var spawned = Host.SpawnOwned(new LocalObjectSpawnRequest(
                new LocalObjectApplyToken(Session, state.ObjectId, new ApplyGeneration(1)),
                LocalObjectSpawnIdentity.FromState(state), 1, state));
            Assert.True(spawned.Value.IsValid);
            handles[state.ObjectId] = spawned.Value;
            shown[state.ObjectId] = state;
            Gizmo.Select(state.ObjectId);
            return state;
        }

        internal LightState Light(Vector3State position)
        {
            var light = new LightState(new RscObjectId(Guid.NewGuid()), new ObjectRevision(1), new RscUserId("a"),
                TestLocations.SharedScene, LightIdentity.Point, position, LightLimits.UnitScale)
            { Location = TestLocations.Default, Color = new LightColor(1, 0, 0) };
            shown[light.ObjectId] = light;
            Gizmo.Select(light.ObjectId);
            return light;
        }

        /// <summary>The receiver applies the authoritative state (the event arrived).</summary>
        internal void Show(AuthoritativeObjectState state, bool drawn = true)
        {
            shown[state.ObjectId] = state;
            if (drawn && handles.TryGetValue(state.ObjectId, out var handle))
                Assert.True(Host.ApplyOwned(handle, state).Succeeded);
        }

        /// <summary>The server's (valid) completion for the update; not authority to apply.</summary>
        internal void Accept(AuthoritativeObjectState updated) =>
            Reply(new ServerCommandResult(ServerCommandStatus.Completed, new ObjectMutationCompletion(
                Guid.NewGuid(), ObjectMutationCompletionKind.Update, false, new ServerSequence(2), updated, null)));

        internal void Reply(ServerCommandResult result) => reply!.SetResult(result);

        internal void Fail(Exception exception) => reply!.SetException(exception);
    }
}

#if RSC_DEVELOPMENT
/// <summary>UI 3 r1: the human gizmo's receipts, for its typed fields and Move to me (no drag setup).</summary>
public sealed class HumanGizmoReceiptTests
{
    private static HumanActorState Human(long revision, float x, float yaw = 0.5f, RscObjectId? id = null) =>
        new(id ?? Id, new ObjectRevision(revision), new RscUserId("a"), TestLocations.SharedScene,
            new string('a', 64), new Vector3State(x, 2, 3), yaw);

    private static readonly RscObjectId Id = new(Guid.NewGuid());

    private sealed class Fixture
    {
        internal Fixture()
        {
            Gizmo = new Core.Actors.Humans.HumanGizmoController((basis, position, yaw) =>
            {
                Sent.Add((basis, position, yaw));
                Reply = new TaskCompletionSource<ServerCommandResult>();
                return Reply.Task;
            }, id => Current?.ObjectId == id ? Current : null, () => Session, () => History.Generation);
            Gizmo.Confirmed = receipt =>
            {
                Receipts.Add(receipt);
                History.Record(receipt);
            };
            Gizmo.Select(Id);
        }

        internal Core.Actors.Humans.HumanGizmoController Gizmo { get; }
        internal TransformHistory History { get; } = new();
        internal List<(HumanActorState Basis, Vector3 Position, float Yaw)> Sent { get; } = [];
        internal List<TransformReceipt> Receipts { get; } = [];
        internal TaskCompletionSource<ServerCommandResult>? Reply { get; private set; }
        internal HumanActorState? Current { get; set; } = Human(1, 1);
        internal long Session { get; set; } = 1;

        internal void Accept(HumanActorState updated) =>
            Reply!.SetResult(new ServerCommandResult(ServerCommandStatus.Completed,
                new ObjectMutationCompletion(Guid.NewGuid(), ObjectMutationCompletionKind.Update, false, new ServerSequence(2), updated, null)));
    }

    [Fact]
    public void MoveToMeAndTypedFieldsRaiseAReceiptAndUndoKeepsTheFacing()
    {
        var fixture = new Fixture();
        var start = fixture.Current!;
        // Move to me: position only, the facing is kept.
        Assert.True(fixture.Gizmo.Apply(start, new Vector3(4, 2, 3), start.Yaw));
        var moved = Human(2, 4);
        fixture.Accept(moved);
        fixture.Current = moved;
        fixture.Gizmo.Pump();
        Assert.Equal(EditOrigin.Edit, Assert.Single(fixture.Receipts).Origin);
        Assert.Equal((1, 0), fixture.History.Steps(Id));

        Assert.True(fixture.History.TryBegin(EditOrigin.Undo, moved, out var target));
        Assert.True(fixture.Gizmo.Apply(moved, target.Position, target.Yaw, EditOrigin.Undo));
        Assert.Equal(moved, fixture.Sent[^1].Basis);
        Assert.Equal(new Vector3(1, 2, 3), fixture.Sent[^1].Position);
        fixture.Accept(Human(3, 1));
        fixture.Current = Human(3, 1);
        fixture.Gizmo.Pump();
        Assert.Equal(EditOrigin.Undo, fixture.Receipts[^1].Origin);
        Assert.Equal((0, 1), fixture.History.Steps(Id));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("session")]
    [InlineData("rejected")]
    public void NoHistoryFromALateOrFailedCompletion(string outcome)
    {
        var fixture = new Fixture();
        var start = fixture.Current!;
        Assert.True(fixture.Gizmo.Apply(start, new Vector3(4, 2, 3), start.Yaw));
        switch (outcome)
        {
            case "clear":
                fixture.History.Clear();
                fixture.Accept(Human(2, 4));
                break;
            case "session":
                fixture.Session = 2;
                fixture.Accept(Human(2, 4));
                break;
            default:
                fixture.Reply!.SetResult(new ServerCommandResult(ServerCommandStatus.Rejected, RejectReason: ProtocolRejectReason.StaleRevision));
                break;
        }
        fixture.Current = Human(2, 4);
        fixture.Gizmo.Pump();
        Assert.Equal(0, fixture.History.Count);
    }
}
#endif
