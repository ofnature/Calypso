using Calypso.Core;
using Calypso.Core.Development;

namespace Calypso.Tests.Core;

public class DevelopmentPlannerTests
{
    private const int Log = 9, PalmLeaf = 0, Limestone = 14, Sand = 11, Vine = 8, Clay = 19;

    // MJIBuilding as the sheet holds it (subset): name, rank (Unknown1), materials.
    private static readonly BuildingTier[] Tiers =
    {
        new(0, 0, "Cozy Cabin I", 1, new[] { (10, 10), (PalmLeaf, 10), (Sand, 5), (3, 5), (Vine, 5) }),
        new(0, 1, "Cozy Cabin II", 4, new[] { (10, 15), (Sand, 10), (Limestone, 10), (PalmLeaf, 5), (13, 5) }),
        new(1, 0, "Workshop I", 1, new[] { (Log, 10), (PalmLeaf, 10), (Limestone, 10), (Sand, 5), (Vine, 5) }),
        new(1, 1, "Workshop II", 6, new[] { (Log, 15), (Limestone, 15) }),
        new(2, 0, "Granary I", 5, new[] { (10, 10), (Log, 10), (Clay, 10) }),
    };

    // MJILandmark: Windmill and Tree Fort need development level 2 (rank 4 on the wiki).
    private static readonly LandmarkInfo[] Landmarks =
    {
        new(1, "Quixotic Windmill", 2, 0, 0, new[] { (Log, 15), (Limestone, 15) }),
        new(2, "Towering Tree Fort", 2, 0, 0, new[] { (10, 15), (Log, 15) }),
        new(5, "Water Otter Fountain", 5, 0, 326, new[] { (Limestone, 15) }),
    };

    // MJIVillageDevelopment: level, NPC, rank (Unknown5), builder's tools key item (Unknown6).
    private static readonly PathfinderStep[] Pathfinders =
    {
        new(1, 1043079, "pathological pathfinder mk. I", 1, 0),
        new(2, 1043135, "pathological pathfinder mk. II", 4, 9),
        new(3, 1043136, "pathological pathfinder mk. III", 5, 10),
    };

    private static ToolRecipe Tool(int recipe, string name, int key, ToolPurpose purpose, bool unlocked = true, bool held = false) =>
        new(recipe, name, key, unlocked, held, true, purpose, new[] { (Log, 2) });

    private static readonly ToolRecipe[] Tools =
    {
        Tool(1, "Islekeep's Stone Hammer", 2, ToolPurpose.Gathering, held: true),
        Tool(2, "Islekeep's Shovel", 3, ToolPurpose.Gathering, unlocked: false),
        Tool(6, "Mammet-sized Cropworker's Tools", 7, ToolPurpose.HandIn),
        Tool(14, "Basic Mammet-sized Builder's Tools", 9, ToolPurpose.Builders),
        Tool(15, "Better Mammet-sized Builder's Tools", 10, ToolPurpose.Builders),
    };

    /// <summary>Saar at 22:47 2026-10-19: rank 4, Cabin I, Workshop I on place 1, development level 1, Facility II free.</summary>
    private static DevelopmentInput Saar(int rank = 4, int dev = 1, int freeFacility = 1, int freeLandmark = 0, Func<int, int>? pouch = null,
        BuildingState? workshop = null) => new(
        rank, dev, 1,
        new[] { workshop ?? new BuildingState(1, false, 0, 1), default, default, default },
        new BuildingState[2],
        new byte[5],
        freeFacility,
        freeLandmark,
        pouch ?? (_ => 99));

    private static IReadOnlyList<DevelopmentTask> Plan(DevelopmentInput s) => DevelopmentPlanner.Plan(s, Tiers, Landmarks, Pathfinders, Tools);

    [Fact]
    public void Rank4PlanAsTheWikiHasIt()
    {
        var plan = Plan(Saar());

        // Only the builder's tools Mk. II takes; no cropworker's tools (handed in later), no locked shovel.
        Assert.Equal(new[] { "Basic Mammet-sized Builder's Tools" }, plan.Where(t => t.Kind == DevelopmentKind.CraftTool).Select(t => t.Name));
        // [REPLACED: the cabin upgrade was by hand until probe 12 recorded it (2026-11-12)]
        // Assert.Contains(plan, t => t is { Kind: DevelopmentKind.Upgrade, Name: "Cozy Cabin II", State: DevelopmentState.NeedsRecording });
        Assert.Contains(plan, t => t is { Kind: DevelopmentKind.Upgrade, Name: "Cozy Cabin II", State: DevelopmentState.Ready, Row: 0 });
        Assert.Contains(plan, t => t is { Kind: DevelopmentKind.Construct, Name: "Workshop I", State: DevelopmentState.Ready, Row: 1 });
        // [REPLACED: the pathfinder visit was by hand until probe 13 recorded it (2026-11-12); it waits for its tools now]
        // Assert.Contains(plan, t => t is { Kind: DevelopmentKind.Pathfinder, Name: "pathological pathfinder mk. II", State: DevelopmentState.NeedsRecording });
        Assert.Contains(plan, t => t is { Kind: DevelopmentKind.Pathfinder, Name: "pathological pathfinder mk. II", State: DevelopmentState.Waiting,
            Note: "needs the Basic Mammet-sized Builder's Tools" });
        Assert.DoesNotContain(plan, t => t.Kind == DevelopmentKind.Landmark); // no landmark place before Mk. II
        Assert.Contains(plan, t => t is { Name: "Workshop II", State: DevelopmentState.Waiting, Note: "needs rank 6" });
    }

    [Fact]
    public void LandmarksAreChoicesOnceAPlaceOpens()
    {
        var plan = Plan(Saar(dev: 2, freeLandmark: 1));
        var landmarks = plan.Where(t => t.Kind == DevelopmentKind.Landmark).Select(t => t.Name).ToList();
        Assert.Equal(new[] { "Quixotic Windmill", "Towering Tree Fort" }, landmarks); // the Otter Fountain needs its quest
    }

    [Fact]
    public void MaterialsAreCountedCumulatively()
    {
        // 15 limestone: Cabin II takes 10 of it, so Workshop I (10) is 5 short.
        var plan = Plan(Saar(pouch: row => row == Limestone ? 15 : 99));
        var workshop = plan.Single(t => t.Name == "Workshop I");
        Assert.Equal(DevelopmentState.NeedsMaterials, workshop.State);
        Assert.Equal(new[] { (Limestone, 5) }, workshop.Missing);
        Assert.Empty(plan.Single(t => t.Name == "Cozy Cabin II").Missing);
    }

    [Fact]
    public void OnceGranariesOpenTheFacilityChoiceIsByHand()
    {
        var plan = Plan(Saar(rank: 5));
        var construct = plan.Single(t => t.Kind == DevelopmentKind.Construct);
        Assert.Equal("Granary I", construct.Name); // a granary first, as the wiki does it
        Assert.Equal(DevelopmentState.NeedsRecording, construct.State);
    }

    [Fact]
    public void AnUpgradeUnderConstructionWaits()
    {
        var plan = Plan(Saar(rank: 6, workshop: new BuildingState(1, true, 2, 1)));
        var upgrade = plan.Single(t => t.Name == "Workshop II");
        Assert.Equal(DevelopmentState.Waiting, upgrade.State);
        Assert.Contains("2 h", upgrade.Note);
    }

    private static readonly ExpansionTier[] Expansions =
    {
        new(0, 2, "Cropland II", 1000), new(0, 3, "Cropland III", 1500),
        new(1, 2, "Pasture II", 1000), new(1, 3, "Pasture III", 1500),
    };

    private static IReadOnlyList<DevelopmentTask> PlanWith(DevelopmentInput s) => DevelopmentPlanner.Plan(s, Tiers, Landmarks, Pathfinders, Tools, Expansions);

    [Fact]
    public void CroplandAndPastureExpandWhenTheCowriesAreThere()
    {
        // Korha 2026-11-12: development level 2, both at level I, 1,000 cowries each.
        var korha = Saar(dev: 2) with { Farm = new BuildingState(1, false, 0), Pasture = new BuildingState(1, false, 0), Cowries = 2500 };
        var plan = PlanWith(korha).Where(t => t.Kind == DevelopmentKind.Expand).ToList();
        Assert.Equal(new[] { ("Cropland II", DevelopmentState.Ready, 0), ("Pasture II", DevelopmentState.Ready, 1) }, plan.Select(t => (t.Name, t.State, t.Row)));

        // 1,500 cowries pay for one of them only.
        var poorer = PlanWith(korha with { Cowries = 1500 }).Where(t => t.Kind == DevelopmentKind.Expand).ToList();
        Assert.Equal(DevelopmentState.Ready, poorer[0].State);
        Assert.Equal((DevelopmentState.Waiting, "needs 1,000 seafarer's cowries"), (poorer[1].State, poorer[1].Note));
    }

    [Fact]
    public void AnExpansionWaitsForItsLandAndForTheOneUnderWay()
    {
        var early = Saar(dev: 1) with { Farm = new BuildingState(1, false, 0), Pasture = new BuildingState(1, true, 2), Cowries = 5000 };
        var plan = PlanWith(early).Where(t => t.Kind == DevelopmentKind.Expand).ToList();
        Assert.Equal((DevelopmentState.Waiting, "needs development level 2"), (plan[0].State, plan[0].Note));
        Assert.Equal((DevelopmentState.Waiting, "under construction (2 h left)"), (plan[1].State, plan[1].Note));

        // No hours left but still under construction: it has to be completed at the mammet, and that costs nothing.
        var built = Saar(dev: 2) with { Farm = new BuildingState(1, true, 0), Pasture = new BuildingState(1, false, 0), Cowries = 1000 };
        var finish = PlanWith(built).Where(t => t.Kind == DevelopmentKind.Expand).ToList();
        Assert.Equal(("Cropland II", DevelopmentState.Ready, 1), (finish[0].Name, finish[0].State, finish[0].Slot));
        Assert.Equal(("Pasture II", DevelopmentState.Ready, 0), (finish[1].Name, finish[1].State, finish[1].Slot)); // the 1,000 are still there

        // Level III is the last: nothing after it.
        var done = Saar(dev: 5) with { Farm = new BuildingState(3, false, 0), Pasture = new BuildingState(3, false, 0) };
        Assert.DoesNotContain(PlanWith(done), t => t.Kind == DevelopmentKind.Expand);
    }

    [Fact]
    public void TheFirstOpenLandmarkIsBuiltAndTheRestAreAlternatives()
    {
        var plan = Plan(Saar(dev: 2, freeLandmark: 1)).Where(t => t.Kind == DevelopmentKind.Landmark).ToList();
        Assert.Equal(("Quixotic Windmill", DevelopmentState.Ready, 1), (plan[0].Name, plan[0].State, plan[0].Row));
        Assert.Equal(("Towering Tree Fort", DevelopmentState.Waiting), (plan[1].Name, plan[1].State));

        // Short of limestone: the chosen landmark is gathered for, like any other task.
        var shortOf = Plan(Saar(dev: 2, freeLandmark: 1, pouch: row => row == Limestone ? 0 : 99)).First(t => t.Kind == DevelopmentKind.Landmark);
        Assert.Equal(DevelopmentState.NeedsMaterials, shortOf.State);
    }

    [Fact]
    public void WhatIsBuiltButNotCompletedComesFirst()
    {
        // Korha 2026-11-28: second workshop (slot 1, place 1) and the Windmill, both under construction with no hours left.
        var korha = new DevelopmentInput(4, 2, 2,
            new[] { new BuildingState(1, false, 0, 2), new BuildingState(1, true, 0, 1), default, default },
            new BuildingState[2], new byte[] { 1, 0, 0, 0, 0 }, 0, 0, _ => 99,
            LandmarkUnderConstruction: new[] { true, false, false, false, false }, LandmarkHours: new byte[5]);
        var plan = Plan(korha);
        Assert.Equal(new[] { ("Workshop I", 1, 1), ("Quixotic Windmill", 3, 0) },
            plan.TakeWhile(t => t.Kind == DevelopmentKind.Complete).Select(t => (t.Name, t.Row, t.Slot)));
        Assert.All(plan.Where(t => t.Kind == DevelopmentKind.Complete), t => Assert.Equal(DevelopmentState.Ready, t.State));

        // With hours left there is nothing to complete yet.
        var waiting = korha with { Workshops = new[] { new BuildingState(1, true, 2, 1), default, default, default }, LandmarkHours = new byte[] { 12, 0, 0, 0, 0 } };
        Assert.DoesNotContain(Plan(waiting), t => t.Kind == DevelopmentKind.Complete);
    }

    [Fact]
    public void ThePathfinderIsVisitedOnceItsToolsAreHeld()
    {
        var held = Tools.Select(t => t.KeyItemRow == 9 ? t with { Held = true } : t).ToList();
        var plan = DevelopmentPlanner.Plan(Saar(), Tiers, Landmarks, Pathfinders, held);
        Assert.Contains(plan, t => t is { Kind: DevelopmentKind.Pathfinder, State: DevelopmentState.Ready, Row: 2 });
        Assert.DoesNotContain(plan, t => t.Kind == DevelopmentKind.CraftTool); // held tools aren't crafted again
    }

    [Fact]
    public void OnlyTheCabinUpgradeIsCalypsosToDo()
    {
        // Rank 6: Workshop II is allowed, but only the cabin's upgrade has been recorded.
        var plan = Plan(Saar(rank: 6));
        Assert.Equal(DevelopmentState.Ready, plan.Single(t => t.Name == "Cozy Cabin II").State);
        Assert.Equal(DevelopmentState.NeedsRecording, plan.Single(t => t.Name == "Workshop II").State);
    }

    [Fact]
    public void BuildersToolsWaitForTheirPathfinder()
    {
        // Mk. II done (level 2) but rank 4 < Mk. III's 5: no builder's tools yet; the pathfinder waits on the rank.
        var plan = Plan(Saar(dev: 2));
        Assert.DoesNotContain(plan, t => t.Kind == DevelopmentKind.CraftTool);
        Assert.Contains(plan, t => t is { Kind: DevelopmentKind.Pathfinder, State: DevelopmentState.Waiting });
    }
}
