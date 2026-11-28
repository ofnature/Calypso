using System;
using System.Collections.Generic;
using System.Linq;
using Calypso.Core;
using Calypso.Core.Progression;
using Calypso.Core.Tasks;
using Calypso.Game;

namespace Calypso.Progression;

/// <summary>
/// Construct a building at a free logboard, the way probes 10 (Workshop I at Facility II, Korha) and 11 (Cozy Cabin I,
/// Saar) recorded it — the two were identical (claude-memory.md "Probe 10"):
/// walk to the logboard → interact → SelectString [i:0] (its first option constructs; the other is "Nothing.") →
/// MJIBuilding: [i:1,i:1] → [i:0,i:1] → [i:2,U] → [i:3,U] + [i:-2] (close=false) → "Skip cutscene?" [i:0] →
/// materials gone and the building appears.
///
/// What [1,x] and [0,x] select is not settled (both recordings offered one category with one building), so Calypso only
/// clicks when the window shows exactly that shape with the building it wants, and stops otherwise.
/// </summary>
public sealed class ConstructRun
{
    private const string Menu = "SelectString";
    private const string Window = "MJIBuilding";
    private const float InteractRange = 3f;
    private const int TierNameIndex = 12; // MJIBuilding AtkValues[12] = the entry ("Workshop I", "Cozy Cabin I")
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ClickGap = TimeSpan.FromSeconds(0.7);

    private enum Phase
    {
        Walk,
        Menu,
        Window,
        After,
    }

    private readonly IslandActions _act;
    private readonly IslandTravel _nav;
    private readonly IslandLayout _layout;

    private Buildable _build = null!;
    private BuildingPlace? _place;
    private Phase _phase;
    private DateTime _phaseStart;
    private DateTime _lastAction;
    private DateTime? _readySince;
    private int _clicks;
    private int _interactTries;
    private int _skipAnswers;
    private int _startProgress;

    public ConstructRun(IslandActions act, IslandTravel nav, IslandLayout layout)
    {
        _act = act;
        _nav = nav;
        _layout = layout;
    }

    /// <summary>
    /// Upgrade the cozy cabin to its next tier at its own logboard. Probe 12 (Korha 2026-11-12, Cozy Cabin II): the same
    /// clicks as a construction — the menu's first option is "Renovate the cozy cabin.", MJIBuilding shows the next tier
    /// at [12], and the cabin's level goes up as soon as the cutscene prompt is answered (no construction time).
    /// Only the cabin: a workshop's or granary's upgrade isn't recorded.
    /// </summary>
    public void BeginUpgrade(Buildable build, BuildingPlace place, IslandSnapshot island, DateTime now)
    {
        Begin(build, island, now);
        _place = place;
        _upgradeFrom = island.CabinLevel;
    }

    /// <summary>The cabin's level when an upgrade began; 0 = this run constructs something new.</summary>
    private int _upgradeFrom;

    /// <summary>
    /// Construct a landmark at a free landmark place. Probe 16 (Korha 2026-11-12, Quixotic Windmill at Landmark I,
    /// EObj 2013010): the logboard offers "Construct a landmark." / "Nothing."; MJIBuilding lists the choices as
    /// name/icon pairs from [12] ("Quixotic Windmill", icon, "Towering Tree Fort", icon); [i:1, i:n] selects the n-th,
    /// then the same [0,1] → [2,U] → [3,U] + [-2] as any construction. No cutscene prompt; one line of talk follows.
    /// The place then holds the landmark's row (MJIManager landmark ids).
    /// </summary>
    public void BeginLandmark(Buildable build, BuildingPlace place, int landmarkRow, IslandSnapshot island, DateTime now)
    {
        Begin(build, island, now);
        _place = place;
        _landmarkRow = landmarkRow;
    }

    /// <summary>The MJILandmark row being built; 0 = not a landmark.</summary>
    private int _landmarkRow;

    /// <summary>
    /// Finish a construction whose time has run out: walk to its place's logboard and interact — that is all there is to
    /// it (user 2026-11-28, Korha at the Facility I Logboard, EObj 2013005; NOT probe-recorded). Whatever follows is
    /// handled the cautious way: talk is advanced, a prompt shaped like the recorded "Skip cutscene?" gets its first
    /// option, and the board's own "What will you do?" menu — which would mean the board wants something else — stops
    /// the run. Done when <paramref name="done"/> says the place is no longer under construction.
    /// </summary>
    public void BeginComplete(string name, BuildingPlace place, Func<IslandSnapshot, bool> done, IslandSnapshot island, DateTime now)
    {
        Begin(new Buildable(-1, name, name, false, Array.Empty<(int, int)>()), island, now);
        _place = place;
        _done = done;
    }

    /// <summary>Set while completing: true once the place is no longer under construction.</summary>
    private Func<IslandSnapshot, bool>? _done;

    /// <summary>Which entry of the construction window is the wanted one (1 = first).</summary>
    private int _entry = 1;

    public void Begin(Buildable build, IslandSnapshot island, DateTime now)
    {
        _build = build;
        _upgradeFrom = 0;
        _landmarkRow = 0;
        _done = null;
        _entry = 1;
        _place = _layout.FreePlaces(build.Building, island).FirstOrDefault();
        _startProgress = island.Progress;
        _clicks = _interactTries = _skipAnswers = 0;
        _readySince = null;
        _lastAction = DateTime.MinValue;
        Enter(Phase.Walk, now);
    }

    public StepResult Step(IslandSnapshot island, DateTime now)
    {
        _nav.Update(now);
        if (Built(island))
        {
            if (!_act.Busy && !_act.IsAddonVisible(Menu))
            {
                _act.ReleaseDialogue();
                return StepResult.Succeeded($"{(_done != null ? "completed" : "constructed")} {_build.TierName}");
            }

            if (_act.InEvent)
                _act.KeepDialogueAdvancing(); // a landmark is followed by a line of talk (probe 16)
            var r = Answer(now); // the cutscene prompt can come after the building already counts as built
            return r.Outcome == StepOutcome.Failed ? StepResult.Succeeded($"constructed {_build.TierName} ({r.Detail})") : r;
        }

        if (_place == null)
            return StepResult.Failed($"no free logboard for {_build.TierName} (village development level {island.VillageDevelopmentLevel})");

        return _phase switch
        {
            Phase.Walk => Walk(now),
            Phase.Menu => ChooseConstruct(now),
            Phase.Window => Click(now),
            // [REPLACED: completing at a logboard has its own waiting rules]
            // Phase.After => now - _phaseStart < TimeSpan.FromSeconds(45)
            //     ? Answer(now)
            //     : StepResult.Failed($"{_build.TierName} did not appear after confirming the construction"),
            Phase.After => _done != null ? AfterComplete(now)
                : now - _phaseStart < TimeSpan.FromSeconds(45)
                    ? Answer(now)
                    : StepResult.Failed($"{_build.TierName} did not appear after confirming the construction"),
            _ => StepResult.Failed("unknown phase"),
        };
    }

    // [REPLACED: the dialogue lease taken after a landmark has to be given back too]
    // public void Abort() => _nav.Stop();
    public void Abort()
    {
        _nav.Stop();
        _act.ReleaseDialogue();
    }

    // [REPLACED: a cabin counted as built at any level, so an upgrade would have "finished" before it started]
    // private bool Built(IslandSnapshot island) =>
    //     island.Progress != _startProgress
    //     || (_build.Building == 0 ? island.CabinLevel > 0
    //         : (_build.Building == 1 ? island.Workshops : island.Granaries).Any(b => b.IsBuilt && b.PlaceId == _place?.Row));
    /// <summary>After interacting with a finished construction's logboard: let its scene play out, try again if nothing happened.</summary>
    private StepResult AfterComplete(DateTime now)
    {
        if (_act.InEvent)
            _act.KeepDialogueAdvancing();
        if (now - _phaseStart > TimeSpan.FromSeconds(45))
            return StepResult.Failed($"{_build.TierName} is still under construction after using its logboard — complete it by hand with the probe recording");
        if (!_act.Busy && !_act.IsAddonVisible(Menu) && now - _phaseStart > TimeSpan.FromSeconds(8) && _interactTries < 3)
        {
            Enter(Phase.Walk, now);
            return StepResult.Running("trying the logboard again");
        }

        return Answer(now);
    }

    private bool Built(IslandSnapshot island) => _done != null ? _done(island)
        : _landmarkRow > 0
        ? _place != null && _place.Row < island.LandmarkIds.Count && island.LandmarkIds[_place.Row] == _landmarkRow
        : _upgradeFrom > 0
        ? island.CabinLevel > _upgradeFrom
        : island.Progress != _startProgress
          || (_build.Building == 0 ? island.CabinLevel > 0
              : (_build.Building == 1 ? island.Workshops : island.Granaries).Any(b => b.IsBuilt && b.PlaceId == _place?.Row));

    private StepResult Walk(DateTime now)
    {
        if (_nav.Provider.Length == 0)
            return StepResult.Failed(_nav.Unavailable);

        var board = _act.Nearest(_place!.Logboard);
        var where = board?.Position ?? _layout.EObjPosition(_place.Logboard);
        if (where == null)
            return StepResult.Failed($"logboard {_place.Logboard} isn't in the island layout");
        if (board == null && _act.DistanceTo(where.Value) < 5f)
            return StepResult.Failed($"the logboard for {_build.TierName} isn't where the layout puts it");

        if (board != null && _act.DistanceTo(board.Position) <= InteractRange && !_nav.IsMoving)
        {
            if (_done != null)
            {
                if (_act.Busy)
                    return StepResult.Running($"completing {_build.TierName}");
                _interactTries++;
                _lastAction = now;
                _act.Interact(board);
                Enter(Phase.After, now);
                return StepResult.Running($"completing {_build.TierName} at its logboard");
            }

            if (_act.IsAddonVisible(Menu))
            {
                Enter(Phase.Menu, now);
                return StepResult.Running("reading the logboard");
            }

            if (now - _lastAction > TimeSpan.FromSeconds(3))
            {
                if (++_interactTries > 3)
                    return StepResult.Failed("the logboard didn't open its menu");
                _lastAction = now;
                _act.Interact(board);
            }

            return StepResult.Running("opening the logboard");
        }

        if (!_nav.IsMoving && now - _lastAction > TimeSpan.FromSeconds(3))
        {
            _lastAction = now;
            _nav.MoveCloseTo(where.Value, InteractRange - 1f);
        }

        return StepResult.Running($"walking to the logboard for {_build.TierName}");
    }

    private StepResult ChooseConstruct(DateTime now)
    {
        if (_act.IsAddonReady(Window))
        {
            Enter(Phase.Window, now);
            return StepResult.Running("construction window open");
        }

        if (!_act.IsAddonReady(Menu))
            return now - _phaseStart < TimeSpan.FromSeconds(10)
                ? StepResult.Running("waiting for the logboard menu")
                : StepResult.Failed("the logboard menu closed");

        if (now - _lastAction < TimeSpan.FromSeconds(1))
            return StepResult.Running("reading the logboard");

        // Recorded shape: [.., .., title, .., .., .., .., option 0, option 1] with two options ("Construct…", "Nothing.").
        // An empty place offers exactly that; anything else is a place Calypso doesn't understand — leave it alone.
        var options = _act.AddonStrings(Menu).Skip(7).Where(s => s != null).ToList();
        if (options.Count != 2)
        {
            _act.CloseAddon(Menu);
            return StepResult.Failed($"the logboard offered something else ({string.Join(" / ", options)}) — construct it by hand");
        }

        _lastAction = now;
        _act.FireCallback(Menu, true, 0);
        return StepResult.Running($"choosing \"{options[0]}\"");
    }

    private StepResult Click(DateTime now)
    {
        if (!_act.IsAddonVisible(Window))
        {
            if (_clicks >= 4)
            {
                Enter(Phase.After, now);
                return StepResult.Running($"constructing {_build.TierName}");
            }

            return StepResult.Failed("the construction window closed early");
        }

        if (!_act.IsAddonReady(Window))
        {
            _readySince = null;
            return StepResult.Running("waiting for the construction window");
        }

        _readySince ??= now;
        if (now - _readySince.Value < SettleTime || now - _lastAction < ClickGap)
            return StepResult.Running($"constructing {_build.TierName}");

        if (_clicks == 0)
        {
            var shown = _act.AddonStrings(Window);
            // [REPLACED: only the first entry was looked at — a landmark place lists its choices as name/icon pairs
            // from [12] (probe 16), so the wanted one is looked up among them]
            // var entry = shown.Count > TierNameIndex ? shown[TierNameIndex] : null;
            // if (!string.Equals(entry, _build.TierName, StringComparison.OrdinalIgnoreCase))
            // {
            //     _act.FireCallback(Window, false, -2);
            //     return StepResult.Failed($"the construction window offers \"{entry}\", not {_build.TierName} — construct it by hand");
            // }
            var offered = new List<string>();
            for (var i = TierNameIndex; i < shown.Count; i += 2)
            {
                if (!string.IsNullOrEmpty(shown[i]))
                    offered.Add(shown[i]!);
            }

            _entry = offered.FindIndex(o => string.Equals(o, _build.TierName, StringComparison.OrdinalIgnoreCase)) + 1;
            if (_entry == 0)
            {
                _act.FireCallback(Window, false, -2);
                return StepResult.Failed($"the construction window offers \"{string.Join(" / ", offered)}\", not {_build.TierName} — construct it by hand");
            }
        }

        _lastAction = now;
        switch (_clicks++)
        {
            case 0:
                // [REPLACED: always the first entry]
                // _act.FireCallback(Window, true, 1, 1);
                _act.FireCallback(Window, true, 1, _entry);
                break;
            case 1:
                _act.FireCallback(Window, true, 0, 1);
                break;
            case 2:
                _act.FireCallback(Window, true, 2, IslandActions.Undefined);
                break;
            default:
                // The player's confirm and the window's own close came in the same frame.
                _act.FireCallback(Window, true, 3, IslandActions.Undefined);
                _act.FireCallback(Window, false, -2);
                break;
        }

        return StepResult.Running($"constructing {_build.TierName}");
    }

    /// <summary>After confirming: answer "Skip cutscene?" with its first option (as recorded), then wait.</summary>
    private StepResult Answer(DateTime now)
    {
        if (_act.IsAddonReady(Menu) && now - _lastAction > TimeSpan.FromSeconds(1.5))
        {
            if (++_skipAnswers > 3)
                return StepResult.Failed("a menu kept asking after the construction — answer it by hand");
            var options = _act.AddonStrings(Menu).Skip(7).Where(s => s != null).ToList();
            if (options.Count != 2)
                return StepResult.Failed($"an unexpected menu after construction ({string.Join(" / ", options)})");

            // Completing is unrecorded: only the cutscene prompt's shape is answered. Recorded three times as
            // [U, U, title, U, U, i:0, U, yes, no]; a logboard's own menu is [U, U, title, U, i:0, i:4, i:0, …].
            if (_done != null && _act.AddonInts(Menu) is { Count: > 4 } shape && shape[4] != null)
            {
                _act.CloseAddon(Menu);
                return StepResult.Failed($"the logboard opened a menu ({string.Join(" / ", options)}) instead of completing {_build.TierName} — do it by hand with the probe recording");
            }
            _lastAction = now;
            _act.FireCallback(Menu, true, 0);
            return StepResult.Running("skipping the cutscene");
        }

        return StepResult.Running($"constructing {_build.TierName}");
    }

    private void Enter(Phase phase, DateTime now)
    {
        _phase = phase;
        _phaseStart = now;
        _readySince = null;
    }
}
