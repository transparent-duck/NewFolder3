using DeepDungeon.MechanicGeometry;
using DeepDungeon.MechanicPlanning;

namespace MasterPlayer.MechanicRuntime;

// Continuous pursuit with a limited lifetime. Every branch steers the
// pursuer towards its own player trajectory until contact or detonation.
public sealed record EncounterPursuit(ulong SourceId, Vector2 Center, float Speed, float Radius,
    DateTime MoveAt, DateTime DetonateAt, float ObservationLag) : EncounterPathMechanic
{
    private float Clearance => Radius + Speed * ObservationLag + EncounterHintPlanner.HintMargin;

    internal override bool Valid => float.IsFinite(Center.X) && float.IsFinite(Center.Y) &&
        float.IsFinite(Speed) && Speed > 0 && float.IsFinite(Radius) && Radius > 0 &&
        float.IsFinite(ObservationLag) && ObservationLag >= 0 && MoveAt < DetonateAt;
    internal override DateTime Deadline => DetonateAt;
    internal override DateTime? ResolutionAt => MoveAt;
    // Allow a turn on the timescale that the pursuer covers a blast radius.
    internal override double ControlInterval => Radius / Speed;
    internal override double RequiredHorizon(DateTime now) => (Deadline - now).TotalSeconds;

    internal override bool Initialize(ref MechanicBranchState branch, Vector2 position, DateTime now, double start)
    {
        branch.Pursuer = Center;
        branch.PursuitEnd = start + RequiredHorizon(now);
        branch.Pursuing = now >= MoveAt;
        branch.PursuitContact = false;
        return false;
    }

    internal override MechanicTransition Advance(ref MechanicBranchState branch,
        Vector2 from, Vector2 to, double start, double end)
    {
        // Integrate on the simulator's normal movement samples. The launch
        // transition splits a sample exactly when pursuit begins.
        var stop = Math.Min(end, branch.PursuitEnd);
        if (!branch.Pursuing || start >= stop) return new(0, 0, double.PositiveInfinity);
        var target = Vector2.Lerp(from, to, (float)((stop - start) / (end - start)));
        var direction = target - branch.Pursuer;
        var distance = direction.Length();
        var travel = Math.Min(distance, Speed * (float)(stop - start));
        if (distance > 0) branch.Pursuer += direction * (travel / distance);
        // It can detonate early when it catches its target. Keep outside
        // the blast during pursuit, and count that single explosion once.
        var overlap = Clearance - (distance - travel);
        if (overlap <= 0) return new(0, 0, double.PositiveInfinity);
        var exposure = overlap * (stop - start);
        if (branch.PursuitContact) return new(0, exposure, double.PositiveInfinity);
        branch.PursuitContact = true;
        return new(1, exposure, stop, new SDCircle(new(branch.Pursuer.X, branch.Pursuer.Y), Clearance));
    }

    internal override double AddDistance(double distance, in MechanicBranchState a, in MechanicBranchState b) =>
        distance + Vector2.DistanceSquared(a.Pursuer, b.Pursuer);
    internal override double BranchDeadline(in MechanicBranchState branch) => branch.PursuitEnd;
    internal override bool Resolve(ref MechanicBranchState branch, double at)
    {
        branch.Pursuing = true;
        return true;
    }
    internal override bool GrantsImmunity(in MechanicBranchState branch, uint status) => false;
    internal override void Sample(ref MechanicBranchState branch, double time, Random random) { }
    internal override PlanScore ScoreTerminal(in MechanicBranchState branch, double time, PlanScore score) => score;
}
