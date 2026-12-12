using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;

using WayCargo.BuildingBlocks.Domain;
using WayCargo.BuildingBlocks.Infrastructure;
using WayCargo.Cargo.Contracts.V1;
using WayCargo.Fleet.Contracts.V1;
using WayCargo.Packing.Application;
using WayCargo.Packing.Contracts.V1;

using Xunit.Abstractions;

namespace WayCargo.Packing.Tests;

public sealed class PackingTests(ITestOutputHelper output)
{
    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    private static VehicleSpecSnapshot Vehicle => new(Id(1000), 1, Id(1001), true, "Box",
        new(4000, 1000, 3000), new(0, 0, 1000, 3000), 5000, 6000, null, 1000,
        [new(0, 500, 5000), new(4000, 500, 5000)], new(-10, 20), []);

    private static Piece Piece(int n, int x = 1000, int y = 1000, int z = 1000) => new(Id(n), "Cuboid",
        new(x, y, z), 100, (decimal)x * y * z / 1_000_000_000m, [Orientation.XYZ], true, 1000, true,
        null, [], [], true);

    // Signed IDs describe the exact order. Positive = pickup, negative = delivery.
    private static PackingInput Input(ImmutableArray<Piece> pieces, params int[] moves) =>
        new(Vehicle, pieces, [], [.. moves.Select((n, i) => new Move(Id(100 + i), Id(500 + Math.Abs(n)),
            Id(Math.Abs(n)), n > 0 ? LoadOperation.Pickup : LoadOperation.Delivery))]);

    private static PackingResult Solve(PackingInput input, int budget = 100_000) =>
        new ExtremePointsStrategy().Solve(input, budget, default);

    private static Placement At(int n, int x = 0, int z = 0, int y = 0) => new(Id(n), x, y, z, Orientation.XYZ);

    // Independent fixtures already have canonical set order.
    private static PackingPlan Plan(PackingInput input, params Placement[] places) =>
        new("extreme-points-v2", WireJson.Sha256(input),
            [.. input.RemainingMoves.Zip(places, (m, at) => new PackingStep(m, at))]);

    private static Verification Verify(PackingInput input, params Placement[] places) =>
        new LoadPlanVerifier().Verify(input, Plan(input, places), default);

    [Fact]
    public void RotationAndJambOffsetAreRequired()
    {
        var p = Piece(1, 200, 1200, 300) with { AllowedOrientations = [Orientation.XYZ, Orientation.YXZ] };
        var input = Input([p], 1, -1) with { Vehicle = Vehicle with { Door = new(420, 0, 200, 300) } };
        var result = Solve(input);
        Assert.Equal(PackingStatus.Feasible, result.Status);
        var at = result.Plan!.Steps[0].Placement;
        Assert.Equal(Orientation.YXZ, at.Orientation);
        Assert.Equal(420, at.Ymm);
        var impossible = Solve(input with { Pieces = [p with { AllowedOrientations = [Orientation.XYZ] }] });
        Assert.Equal(PackingStatus.ProvenInfeasible, impossible.Status);
        Assert.Null(impossible.Plan);
    }

    [Fact]
    public void FixedOnboardLoadAndLaterCommitmentReuseSameSpace()
    {
        var p = Piece(1, 4000);
        var input = Input([p, p with { Id = Id(2) }], -1, 2, -2) with { Onboard = [At(1)] };
        var plan = Solve(input).Plan!;
        Assert.Equal(At(1), plan.Steps[0].Placement);
        Assert.Equal(At(2), plan.Steps[1].Placement);
        Assert.True(new LoadPlanVerifier().Verify(input, plan, default).Passed);
    }

    [Fact]
    public void DirectDoorSweepBlocksDeliveryEvenAtSameStop()
    {
        var input = Input([Piece(1), Piece(2)], -1, -2) with { Onboard = [At(1), At(2, 1000)] };
        var first = input.RemainingMoves[0];
        input = input with { RemainingMoves = [first, input.RemainingMoves[1] with
            { StopId = first.StopId, CargoId = first.CargoId }] };
        Assert.Contains("BlockedDoorPath", Verify(input, At(1), At(2, 1000)).Violations);
        Assert.Equal(PackingStatus.NotFoundWithinBudget, Solve(input).Status);
    }

    [Theory]
    [InlineData(1250, 750, true)]
    [InlineData(1249, 750, false)]
    [InlineData(1250, 749, false)]
    public void AxleReactionsIncludeTareAndExactLimit(int front, int rear, bool passed)
    {
        var input = Input([Piece(1, 2000) with { MassKg = 1000 }], 1, -1) with
        { Vehicle = Vehicle with { Supports = [new(0, 500, front), new(4000, 500, rear)] } };
        Assert.Equal(passed, Verify(input, At(1), At(1)).Passed);
    }

    [Fact]
    public void RemovingCounterweightOverloadsFrontAxleBetweenDeliveries()
    {
        var front = Piece(1) with { MassKg = 1000 };
        var input = Input([front, front with { Id = Id(2) }], -2, -1) with
        {
            Vehicle = Vehicle with { Supports = [new(1000, 500, 1600), new(3000, 500, 1600)] },
            Onboard = [At(1), At(2, 3000)]
        };
        // Initially 1500/1500 kg. After unloading the rear box: 1750/250 kg.
        Assert.Contains("AxleReactionLimit", Verify(input, At(2, 3000), At(1)).Violations);
        Assert.Null(Solve(input).Plan);
        var relaxed = input with { Vehicle = input.Vehicle with
            { Supports = [new(1000, 500, 1750), new(3000, 500, 1600)] } };
        Assert.True(Verify(relaxed, At(2, 3000), At(1)).Passed);
    }

    [Theory]
    [InlineData(Orientation.XYZ, 200, 300, 400)]
    [InlineData(Orientation.XZY, 200, 400, 300)]
    [InlineData(Orientation.YXZ, 300, 200, 400)]
    [InlineData(Orientation.YZX, 300, 400, 200)]
    [InlineData(Orientation.ZXY, 400, 200, 300)]
    [InlineData(Orientation.ZYX, 400, 300, 200)]
    public void AsymmetricCuboidMatchesOnlyOnePermutation(Orientation expected, int x, int y, int z)
    {
        var p = Piece(1, 200, 300, 400) with { AllowedOrientations = [.. Enum.GetValues<Orientation>()] };
        var input = Input([p], 1, -1) with { Vehicle = Vehicle with
            { Interior = new(x, y, z), Door = new(0, 0, y, z) } };
        Assert.Equal(expected, Solve(input).Plan!.Steps[0].Placement.Orientation);
    }

    [Fact]
    public void CantileverCanUnloadAnAxleBelowZero()
    {
        var input = Input([Piece(1) with { MassKg = 2000 }], 1, -1) with
        { Vehicle = Vehicle with { Supports = [new(2000, 500, 5000), new(3000, 500, 5000)] } };
        Assert.Contains("AxleReactionLimit", Verify(input, At(1), At(1)).Violations);
    }

    [Fact]
    public void HalfMillimetreCentreAndOneGramMatter()
    {
        var input = Input([Piece(1, 1, 1, 1) with { MassKg = 0.001m }], 1, -1) with
        { Vehicle = Vehicle with { Supports = [new(0, 500, 600), new(1, 500, 500)] } };
        Assert.Contains("AxleReactionLimit", Verify(input, At(1), At(1)).Violations);
    }

    [Fact]
    public void VerifierRejectsCumulativeWeightCantileverAndRemovalOfBase()
    {
        var input = Input([Piece(1) with { MaxTopMassKg = 199 }, Piece(2), Piece(3)], 1, 2, 3, -3, -2, -1);
        var a = At(1);
        var b = At(2, z: 1000);
        var c = At(3, z: 2000);
        Assert.Contains("TopLoadLimit", Verify(input, a, b, c, c, b, a).Violations);
        Assert.Contains("MissingFullSupport", Verify(input, a, b with { Xmm = 1 }, c, c, b, a).Violations);
        input = Input([Piece(1), Piece(2)], 1, 2, -1, -2);
        Assert.Contains("MissingFullSupport", Verify(input, a, b, a, b).Violations);
        input = input with { Pieces = [Piece(1) with { Stackable = false }, Piece(2)] };
        Assert.Contains("TopLoadLimit", Verify(input, a, b, a, b).Violations);
    }

    [Fact]
    public void SolverFindsStackWhenFloorIsFull()
    {
        var input = Input([Piece(1, 4000), Piece(2, 4000), Piece(3, 4000)], 1, 2, 3, -3, -2, -1);
        var result = Solve(input);
        Assert.Equal(PackingStatus.Feasible, result.Status);
        Assert.Equal(2000, result.Plan!.Steps[2].Placement.Zmm);
        var bad = result.Plan with { Steps = result.Plan.Steps.SetItem(0, result.Plan.Steps[1]) };
        Assert.False(new LoadPlanVerifier().Verify(input, bad, default).Passed);
        Assert.False(new LoadPlanVerifier().Verify(input, result.Plan with { InputHash = "changed" }, default).Passed);
        Assert.Contains("MovedOnboardPiece", Verify(Input([Piece(1)], 1, -1), At(1), At(1, 1)).Violations);
    }

    [Fact]
    public void KnownManifestConflictsAreProofsOnlyWhileCoLoaded()
    {
        var a = Piece(1) with { RequiredTemperature = new(-5, 0), Tags = ["food"] };
        var b = Piece(2) with { RequiredTemperature = new(5, 10) };
        void Proof(Piece other, string reason)
        {
            var result = Solve(Input([a, other], 1, 2, -2, -1), 0);
            Assert.Equal(PackingStatus.ProvenInfeasible, result.Status);
            Assert.Contains(reason, result.Reasons);
            Assert.Null(result.Plan);
        }
        Proof(b, "TemperatureConflict");
        Proof(b with { RequiredTemperature = null, IncompatibleTags = ["food"] }, "IncompatibleTags");
        Proof(Piece(2) with { MassKg = 4990 }, "MassLimit");
        Proof(Piece(2, 4000, 1000, 3000), "VolumeLimit");
        Assert.Equal(PackingStatus.Feasible, Solve(Input([a, b], 1, -1, 2, -2)).Status);
    }

    [Fact]
    public void UnknownPhysicsAndCorruptInputsRequireReview()
    {
        var input = Input([Piece(1)], 1, -1);
        foreach (var invalid in new[] {
            input with { Vehicle = Vehicle with { Supports = [] } },
            input with { Pieces = [Piece(1) with { UniformMass = false }] },
            input with { Pieces = [Piece(1) with { MaxTopMassKg = null }] },
            input with { Pieces = [Piece(1) with { ConstraintsKnown = false }] },
            input with { Pieces = [Piece(1) with { Shape = "Cylinder" }] },
            input with { Pieces = [Piece(1) with { VolumeM3 = decimal.MaxValue }] },
            input with { Pieces = [Piece(1) with { MassKg = decimal.MaxValue }] },
            input with { Vehicle = Vehicle with { OperatingRange = null },
                Pieces = [Piece(1) with { RequiredTemperature = new(0, 1) }] },
            input with { Onboard = [At(1)] }, Input([Piece(1)], -1, 1)
        })
        {
            var result = Solve(invalid);
            Assert.Equal(PackingStatus.NeedsManualReview, result.Status);
            Assert.Null(result.Plan);
        }
    }

    [Fact]
    public void LargeCoordinatesDoNotWrap()
    {
        var input = Input([Piece(1, int.MaxValue, int.MaxValue, int.MaxValue)], 1, -1) with
        { Vehicle = Vehicle with { Interior = new(int.MaxValue, int.MaxValue, int.MaxValue),
            Door = new(0, 0, int.MaxValue, int.MaxValue), Supports =
                [new(int.MinValue, 500, 5000), new(int.MaxValue, 500, 5000)] } };
        Assert.True(Verify(input, At(1), At(1)).Passed);
        Assert.Contains("OutsideBody", Verify(input, At(1, int.MaxValue), At(1)).Violations);
    }

    [Fact]
    public void BudgetIsReproducibleAndCancellationIsDistinct()
    {
        var input = Input([Piece(1)], 1, -1);
        Assert.Equal(PackingStatus.NotFoundWithinBudget, Solve(input, 1).Status);
        var plan = Solve(input, 2).Plan!;
        Assert.Equal(WireJson.Sha256(plan), WireJson.Sha256(Solve(input, 2).Plan));
        var stopped = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => new ExtremePointsStrategy().Solve(input, 2, stopped));
        Assert.Throws<OperationCanceledException>(() => new LoadPlanVerifier().Verify(input, plan, stopped));
    }

    [Theory]
    [InlineData(1, 2, 3)]
    [InlineData(1, 3, 2)]
    [InlineData(2, 1, 3)]
    [InlineData(2, 3, 1)]
    [InlineData(3, 1, 2)]
    [InlineData(3, 2, 1)]
    public void FullCrossSectionLoadsObeySingleLaneOracle(int first, int second, int third)
    {
        // No passing or stacking is physically possible in this one-lane body.
        var input = Input([Piece(1), Piece(2), Piece(3)], 1, 2, 3, -first, -second, -third) with
        { Vehicle = Vehicle with { Interior = new(3000, 1000, 1000), Door = new(0, 0, 1000, 1000) } };
        var result = Solve(input);
        Assert.Equal(first == 3 && second == 2 ? PackingStatus.Feasible : PackingStatus.NotFoundWithinBudget,
            result.Status);
    }

    [Fact]
    public void OnboardOverlapAndForgedOrientationFailIndependentReplay()
    {
        var input = Input([Piece(1), Piece(2)], -2, -1) with { Onboard = [At(1), At(2, 999)] };
        Assert.Contains("Overlap", Verify(input, At(2, 999), At(1)).Violations);
        input = Input([Piece(1)], 1, -1);
        Assert.Contains("ForbiddenOrientation", Verify(input, At(1) with { Orientation = Orientation.XZY },
            At(1)).Violations);
    }

    private static VehicleSpecSnapshot Truck => new(Id(1000), 1, Id(1001), true, "Box",
        new(6200, 2400, 2400), new(0, 0, 2400, 2300), 5000, 12_000, null, 7000,
        [new(-1000, 3500, 6500), new(4800, 3500, 9000)], null, []);

    private static VehicleSpecSnapshot Van => new(Id(1000), 1, Id(1001), true, "Box",
        new(4000, 2000, 2000), new(0, 0, 2000, 1900), 1000, 3500, null, 2500,
        [new(-300, 1300, 2000), new(4000, 1200, 2100)], null, []);

    private static ImmutableArray<Piece> Boxes(int first, int count, int x, int y, int z, decimal mass, bool stackable = true) =>
        [.. Enumerable.Range(first, count).Select(n => Piece(n, x, y, z) with
        {
            MassKg = mass, MaxTopMassKg = stackable ? mass * 4 : null, Stackable = stackable,
            AllowedOrientations = [Orientation.XYZ, Orientation.YXZ]
        })];

    private static PackingInput Haul(VehicleSpecSnapshot vehicle, params ImmutableArray<Piece>[] cargo) => new(vehicle,
        [.. cargo.SelectMany(pieces => pieces)], [],
        [.. cargo.SelectMany((pieces, i) => LoadingOrder.AtStop(Id(100 + i), Id(500 + i), LoadOperation.Pickup, pieces)),
         .. cargo.SelectMany((pieces, i) => LoadingOrder.AtStop(Id(200 + i), Id(500 + i), LoadOperation.Delivery, pieces))]);

    public static TheoryData<string, int, int, int, int, int, bool> ManyPieces => new()
    {
        { "Van", 6, 800, 600, 500, 35, true },
        { "Van", 24, 600, 400, 400, 25, true },
        { "Van", 100, 400, 300, 300, 8, true },
        { "Truck", 6, 1200, 800, 1000, 200, false },
        { "Truck", 12, 1200, 800, 1000, 400, false },
        { "Truck", 40, 600, 400, 400, 100, true },
        { "Truck", 128, 600, 400, 400, 30, true }
    };

    [Theory]
    [MemberData(nameof(ManyPieces))]
    public void ManyIdenticalPiecesOfOneCargoFit(string body, int count, int x, int y, int z, int mass, bool stackable)
    {
        var input = Haul(body == "Van" ? Van : Truck, Boxes(1, count, x, y, z, mass, stackable));
        long start = Stopwatch.GetTimestamp();
        var result = Solve(input);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{body} {count}: {result.Status} {string.Join(',', result.Reasons)} {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0}ms"));
        Assert.Equal(PackingStatus.Feasible, result.Status);
        Assert.True(new LoadPlanVerifier().Verify(input, result.Plan!, default).Passed);
    }

    [Fact]
    public void TwoCargoesOfManyPiecesUnloadInEitherOrder()
    {
        var input = Haul(Truck, Boxes(1, 10, 800, 600, 500, 50), Boxes(20, 12, 600, 400, 400, 30));
        long start = Stopwatch.GetTimestamp();
        Assert.Equal(PackingStatus.Feasible, Solve(input).Status);
        var crossed = input.RemainingMoves;
        input = input with { RemainingMoves = [.. crossed.Take(22), .. crossed.Skip(32), .. crossed.Skip(22).Take(10)] };
        Assert.Equal(PackingStatus.Feasible, Solve(input).Status);
        output.WriteLine($"{Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0}ms");
    }

    [Theory]
    [InlineData(24, 8)]
    [InlineData(30, 4)]
    public void FirstCargoLeavesFloorForTheOneCollectedOnTheWay(int books, int machines)
    {
        // The second cargo is picked up later and leaves earlier, so it must stand closer to the door.
        var far = Boxes(1, books, 600, 400, 400, 15);
        var near = Boxes(50, machines, 800, 600, 600, 30);
        var input = Haul(Van, far, near);
        input = input with { RemainingMoves = [.. input.RemainingMoves.Take(books + machines),
            .. input.RemainingMoves.Skip(2 * books + machines), .. input.RemainingMoves.Skip(books + machines).Take(books)] };
        long start = Stopwatch.GetTimestamp();
        var result = Solve(input);
        output.WriteLine($"Van {books}+{machines}: {result.Status} {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0}ms");
        Assert.Equal(PackingStatus.Feasible, result.Status);
    }

    [Fact]
    public void PalletsBeyondTheFloorAreNotPlaced()
    {
        // Nine pallets that cannot be stacked need more floor than the van has.
        var input = Haul(Van, Boxes(1, 9, 1200, 800, 700, 50, stackable: false));
        long start = Stopwatch.GetTimestamp();
        var result = Solve(input);
        output.WriteLine($"Van impossible: {result.Reasons[0]} {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0}ms");
        Assert.Equal(PackingStatus.NotFoundWithinBudget, result.Status);
    }

    [Fact]
    public void LargePiecesGoInFirstAndTheLastLoadedComesOutFirst()
    {
        ImmutableArray<Piece> pieces = [Piece(1, 500), Piece(2, 2000), Piece(3, 500) with { MassKg = 300 }];
        Assert.Equal([Id(2), Id(3), Id(1)], LoadingOrder.AtStop(Id(9), Id(8), LoadOperation.Pickup, pieces).Select(m => m.PieceId));
        Assert.Equal([Id(1), Id(3), Id(2)], LoadingOrder.AtStop(Id(9), Id(8), LoadOperation.Delivery, pieces).Select(m => m.PieceId));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(8, true)]
    public void MeasureRoundTrips(int count, bool constrained = false)
    {
        int[] ids = [.. Enumerable.Range(1, count)];
        var input = Input([.. ids.Select(n => Piece(n, 4000 / count))],
            [.. ids, .. ids.Reverse().Select(n => -n)]);
        if (constrained)
            input = input with { Pieces = [.. ids.Select(n => Piece(n) with { Stackable = false })] };
        int budget = constrained ? 1000 : 100_000;
        var expected = constrained ? PackingStatus.NotFoundWithinBudget : PackingStatus.Feasible;
        for (int i = 0; i < 10; i++) Assert.Equal(expected, Solve(input, budget).Status);
        double[] samples = new double[100];
        for (int i = 0; i < samples.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            var result = Solve(input, budget);
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.Equal(expected, result.Status);
        }
        Array.Sort(samples);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"pieces={count} budget={budget} samples=100 p50={samples[49]:F3}ms p95={samples[94]:F3}ms p99={samples[98]:F3}ms"));
    }
}
