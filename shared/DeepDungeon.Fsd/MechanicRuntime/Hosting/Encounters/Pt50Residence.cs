using DeepDungeon.MechanicGeometry;

namespace MasterPlayer.MechanicRuntime;

internal sealed class Pt50Residence
{
    private const double ResidenceSeconds = 4, ResidenceSafetyMargin = 1;
    private bool _wasSafe, _wasCertainSand;
    private DateTime _entryDeadline, _lastAt;
    private WPos _lastPosition;
    private double _safeContact, _immunityContact;

    internal EncounterResidenceHazard Observe(ShapeDistance shape, WPos position, DateTime now, DateTime expiry, bool immune, DateTime? windAt)
    {
        var distance = shape.Distance(position);
        var safe = distance >= EncounterHintPlanner.HintMargin;
        var dt = _lastAt == default ? 0 : Math.Max(0, (now - _lastAt).TotalSeconds);
        var continuous = dt < .25 && (position - _lastPosition).LengthSq() <= (float)Math.Pow(6 * dt + .15, 2);
        _safeContact = safe && _wasSafe && continuous ? _safeContact + dt : 0;
        _immunityContact = distance < -EncounterHintPlanner.HintMargin && _wasCertainSand && continuous ? _immunityContact + dt : 0;
        // Status receipts establish the current episode. Geometry alone never
        // clears an observed deadline; contact timers predict candidate futures.
        if (expiry != default) _entryDeadline = expiry;
        else if (safe) _entryDeadline = DateTime.MaxValue;
        else if (_entryDeadline == default || _entryDeadline == DateTime.MaxValue || _wasSafe)
            _entryDeadline = now.AddSeconds(ResidenceSeconds);
        _lastAt = now; _lastPosition = position; _wasSafe = safe;
        _wasCertainSand = distance < -EncounterHintPlanner.HintMargin;
        return new(shape, _entryDeadline, ResidenceSeconds, 567)
        {
            // Existing bounded-causal research profile, separate from actual receipts.
            ResetDwellSeconds = .3, ImmunityGrantSeconds = .62, ImmunityLossSeconds = 0,
            SafetyMarginSeconds = ResidenceSafetyMargin,
            // ARR records approximately 5 m/s while sinking. Plan both sides
            // of the boundary at that speed until walking supports zone speeds.
            MaximumPlanningSpeed = 5,
            ResetBoundary = shape as IResidenceBoundary,
            InitialSafeContact = _safeContact, InitialImmunityContact = _immunityContact,
            StatusPresent = expiry != default, InitialActive = _entryDeadline != DateTime.MaxValue,
            WindImmune = immune, ImmunityStatusId = 4625, RequiresImmunityAt = windAt,
        };
    }
}
