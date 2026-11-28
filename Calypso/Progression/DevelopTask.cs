using System;
using System.Collections.Generic;
using System.Linq;
using Calypso.Core;
using Calypso.Core.Development;
using Calypso.Core.Progression;
using Calypso.Core.Tasks;
using Calypso.Game;
using Calypso.Gathering;

namespace Calypso.Progression;

/// <summary>
/// Daily-loop task after the tutorial: island development (user request 2026-10-19). Works down the
/// <see cref="DevelopmentPlanner"/>'s list: gathers what the next tasks need (also for the ones Calypso can't do itself
/// yet, so the materials are there when you do them by hand), crafts tools, and constructs new workshops. Runs only
/// while the tutorial has nothing to do itself.
/// </summary>
public sealed class DevelopTask : IIslandTask
{
    private readonly DevelopmentData _dev;
    private readonly ProgressionTask _tutorial;
    private readonly IslandLayout _layout;
    private readonly GatherRun _gather;
    private readonly CraftRun _craft;
    private readonly ConstructRun _construct;
    private readonly TalkRun _talk;
    private readonly IslandActions _act;
    private readonly Func<int, int> _pouchCount;

    private DevelopmentTask? _current;
    private bool _gathering;
    private int _done;
    private readonly Dictionary<string, int> _gathers = new();

    /// <summary>After a pathfinder visit: its last line is still on screen (probe 13) — let it finish before the next task.</summary>
    private DateTime? _settleUntil;

    public DevelopTask(DevelopmentData dev, ProgressionTask tutorial, IslandLayout layout, GatherRun gather, CraftRun craft, ConstructRun construct,
        TalkRun talk, IslandActions act, Func<int, int> pouchCount)
    {
        _talk = talk;
        _act = act;
        _dev = dev;
        _tutorial = tutorial;
        _layout = layout;
        _gather = gather;
        _craft = craft;
        _construct = construct;
        _pouchCount = pouchCount;
    }

    public string Id => "progress.develop";
    public string Name => "Develop the island";
    public TimeSpan Timeout => TimeSpan.FromMinutes(45);

    public IReadOnlyList<DevelopmentTask> Plan(IslandSnapshot island) => _dev.Plan(island, _pouchCount);

    /// <summary>Calypso acts on: anything it can do, and gathering for anything waiting only on materials or a recording.</summary>
    // [REPLACED: landmarks were left out — a choice only the player made. The planner now picks one (probe 16)]
    // private static bool Actionable(DevelopmentTask t) =>
    //     t.Kind != DevelopmentKind.Landmark && (t.State is DevelopmentState.Ready or DevelopmentState.NeedsMaterials
    //                                             || (t.State == DevelopmentState.NeedsRecording && t.Missing.Count > 0));
    private static bool Actionable(DevelopmentTask t) =>
        t.State is DevelopmentState.Ready or DevelopmentState.NeedsMaterials || (t.State == DevelopmentState.NeedsRecording && t.Missing.Count > 0);

    /// <summary>The "something new here" icon a mammet's menu puts on its expansion entry (probes 14/15).</summary>
    private const long ExpandIcon = 61411;

    /// <summary>
    /// A mammet's menu (SelectIconString: icon at [6 + 3k], text at [7 + 3k]) → the entry carrying
    /// <see cref="ExpandIcon"/> ("Expand the cropland." / "Expand the pasture.", the second of five when recorded; the
    /// same entry reads "Complete expansion of the …" once the work is done — probe 17);
    /// the cowrie question or the cutscene prompt after it (SelectString) → its first option.
    /// </summary>
    private int? ExpandChoice(string menu)
    {
        if (menu != "SelectIconString")
            return 0;
        var values = _act.AddonInts(menu);
        var marked = Enumerable.Range(0, 8).Where(k => 6 + 3 * k < values.Count && values[6 + 3 * k] == ExpandIcon).ToList();
        return marked.Count == 1 ? marked[0] : null;
    }

    /// <summary>The place (and so the logboard) of a finished construction: 1 workshop / 2 granary by its PlaceId, 3 landmark by place.</summary>
    private BuildingPlace? CompletePlace(IslandSnapshot island, DevelopmentTask t)
    {
        if (t.Row == 3)
            return _dev.LandmarkPlace(t.Slot);
        var list = t.Row == 1 ? island.Workshops : island.Granaries;
        return t.Slot < list.Count ? _layout.Places.FirstOrDefault(p => !p.ForCabin && p.Row == list[t.Slot].PlaceId) : null;
    }

    private static bool UnderConstruction(IslandSnapshot island, int row, int slot)
    {
        if (row == 3)
            return slot < island.LandmarkUnderConstruction.Count && island.LandmarkUnderConstruction[slot];
        var list = row == 1 ? island.Workshops : island.Granaries;
        return slot < list.Count && list[slot].UnderConstruction;
    }

    /// <summary>Changes when an expansion starts (under construction) or finishes (level).</summary>
    private static int ExpandProgress(IslandSnapshot island, int kind)
    {
        var place = kind == 0 ? island.Farm : island.Pasture;
        return place.Level * 2 + (place.UnderConstruction ? 1 : 0);
    }

    public TaskCheck Check(IslandSnapshot island, CycleLedger ledger)
    {
        if (!UnlockTask.Unlocked || !island.Available)
            return TaskCheck.Blocked("the island isn't unlocked yet");
        if (_tutorial.Check(island, ledger).State == TaskState.Ready)
            return TaskCheck.Blocked("the tutorial comes first");

        var plan = Plan(island);
        if (plan.FirstOrDefault(Actionable) is { } next)
        {
            if (!island.InSanctuary)
                return TaskCheck.Blocked("not on the island");
            return TaskCheck.Ready(Describe(next));
        }

        var byHand = plan.Where(t => t.State == DevelopmentState.NeedsRecording).Select(t => t.Name).Distinct().ToList();
        if (byHand.Count > 0)
            return TaskCheck.Blocked($"materials ready — do by hand: {string.Join(", ", byHand.Take(4))}{(byHand.Count > 4 ? "…" : "")}");
        var waiting = plan.FirstOrDefault(t => t.State == DevelopmentState.Waiting);
        return TaskCheck.Done(waiting == null ? "nothing to develop right now" : $"waiting: {waiting.Name} ({waiting.Note})");
    }

    public void Begin(TaskContext context)
    {
        _done = 0;
        _settleUntil = null;
        _gathers.Clear();
        Start(context);
    }

    public StepResult Step(TaskContext context)
    {
        if (_current == null)
            return Finish();

        if (_settleUntil is { } until)
        {
            if (_act.InEvent && context.UtcNow < until)
            {
                _act.KeepDialogueAdvancing();
                return StepResult.Running($"{_current.Name}: finishing the conversation");
            }

            _act.ReleaseDialogue();
            _settleUntil = null;
            Start(context);
            return _current == null ? Finish() : StepResult.Running(Describe(_current));
        }

        StepResult sub;
        if (_gathering)
            sub = _gather.Step(context.UtcNow);
        else if (_current.Kind == DevelopmentKind.CraftTool)
            sub = _craft.Step(context.UtcNow);
        else if (_current.Kind == DevelopmentKind.Pathfinder)
            sub = _talk.Step(context.UtcNow, context.Island.VillageDevelopmentLevel); // done when the development level rises
        else if (_current.Kind == DevelopmentKind.Expand)
            sub = _talk.Step(context.UtcNow, ExpandProgress(context.Island, _current.Row)); // done when the work starts
        else
            sub = _construct.Step(context.Island, context.UtcNow);

        if (sub.Outcome == StepOutcome.Running)
            return StepResult.Running($"{_current.Name}: {sub.Detail}");
        if (sub.Outcome == StepOutcome.Failed)
            return StepResult.Failed($"{_current.Name}: {sub.Detail}");

        if (!_gathering)
            _done++;
        if (!_gathering && _current.Kind is DevelopmentKind.Pathfinder or DevelopmentKind.Expand)
        {
            _settleUntil = context.UtcNow + TimeSpan.FromSeconds(15);
            return StepResult.Running($"{_current.Name}: finishing the conversation");
        }

        Start(context);
        if (_current != null && _gathering && _gathers.GetValueOrDefault(_current.Name) > 2)
            return StepResult.Failed($"{_current.Name}: still short of materials after gathering twice ({string.Join(", ", _current.Missing.Select(m => $"pouch #{m.PouchRow} ×{m.Missing}"))})");
        return _current == null ? Finish() : StepResult.Running(Describe(_current));
    }

    public void Abort()
    {
        _gather.Abort();
        _craft.Abort();
        _construct.Abort();
        _talk.Abort();
    }

    /// <summary>Between nodes while gathering for a development task; crafts and builds run to their end.</summary>
    public bool CanStopHere => _current != null && _gathering && _gather.AtStopPoint;

    private void Start(TaskContext context)
    {
        _current = Plan(context.Island).FirstOrDefault(Actionable);
        if (_current == null)
            return;

        _gathering = _current.Missing.Count > 0;
        if (_gathering)
        {
            _gathers[_current.Name] = _gathers.GetValueOrDefault(_current.Name) + 1;
            _gather.Begin(_current.Missing.ToDictionary(m => m.PouchRow, m => _pouchCount(m.PouchRow) + m.Missing), context.UtcNow);
            return;
        }

        if (_current.Kind == DevelopmentKind.CraftTool)
            _craft.Begin(_current.Row, _current.Name, context.UtcNow);
        else if (_current.Kind == DevelopmentKind.Construct && _layout.Buildings(context.Island).FirstOrDefault(b => b.Building == _current.Row) is { } b)
            _construct.Begin(b with { Done = false }, context.Island, context.UtcNow);
        else if (_current is { Kind: DevelopmentKind.Upgrade, Row: 0 } && _layout.Places.FirstOrDefault(p => p.ForCabin) is { } cabin
                 && _layout.Buildings(context.Island).FirstOrDefault(x => x.Building == 0) is { } home)
            _construct.BeginUpgrade(home with { TierName = _current.Name, Done = false, Materials = _current.Materials }, cabin, context.Island, context.UtcNow);
        // Probe 13 (Korha 2026-11-12, Mk. II): talk → "Spend 500 seafarer's cowries to clear the land?" → first option
        // ("Cut down the trees!") → "Skip cutscene?" → first option → one more line; the development level rises.
        // TalkRun takes the first option of each menu and only succeeds when the level has changed.
        else if (_current.Kind == DevelopmentKind.Pathfinder && _dev.Pathfinders.FirstOrDefault(p => p.Level == _current.Row) is { } finder
                 && _layout.Npcs.Where(n => n.BaseId == finder.Npc).ToList() is { Count: > 0 } npcs)
            _talk.Begin(npcs, context.Island.VillageDevelopmentLevel, context.UtcNow);
        // Probes 14/15 (Korha 2026-11-12): talk to the mammet → its menu → "Expand the …" → two lines → "Spend 1,000
        // seafarer's cowries to expand the …?" → first option → one more line; the place is under construction at once.
        else if (_current.Kind == DevelopmentKind.Expand
                 && _layout.Npcs.Where(n => n.BaseId == DevelopmentData.ExpansionNpc(_current.Row)).ToList() is { Count: > 0 } keepers)
            _talk.Begin(keepers, ExpandProgress(context.Island, _current.Row), context.UtcNow, ExpandChoice);
        else if (_current.Kind == DevelopmentKind.Complete && CompletePlace(context.Island, _current) is { } board)
        {
            var (row, slot) = (_current.Row, _current.Slot);
            _construct.BeginComplete(_current.Name, board, island => !UnderConstruction(island, row, slot), context.Island, context.UtcNow);
        }
        else if (_current.Kind == DevelopmentKind.Landmark && _dev.FreeLandmarkPlace(context.Island) is { } site)
            _construct.BeginLandmark(new Buildable(-1, _current.Name, _current.Name, false, _current.Materials), site, _current.Row, context.Island, context.UtcNow);
        else
            _current = null; // a by-hand task with its materials ready: nothing more for Calypso to do
    }

    private StepResult Finish() => StepResult.Succeeded(_done == 0 ? "materials gathered; nothing left Calypso can do itself" : $"did {_done} development task(s)");

    private static string Describe(DevelopmentTask t) => t.Missing.Count > 0
        ? $"gather for {t.Name}"
        // [REPLACED: an upgrade read "construct Cozy Cabin II"]
        // : t.Kind == DevelopmentKind.CraftTool ? $"craft {t.Name}" : $"construct {t.Name}";
        : t.Kind == DevelopmentKind.CraftTool ? $"craft {t.Name}"
        : t.Kind == DevelopmentKind.Upgrade ? $"upgrade to {t.Name}"
        : t.Kind == DevelopmentKind.Pathfinder ? $"visit the {t.Name}"
        : t.Kind == DevelopmentKind.Complete ? $"complete {t.Name}"
        : t.Kind == DevelopmentKind.Expand ? (t.Slot == 1 ? $"complete {t.Name}" : $"expand to {t.Name}")
        : $"construct {t.Name}";
}
