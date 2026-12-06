namespace Hostlight.Alerting;

/// <summary>What the evaluator knows about an instance before this tick (null state = ok, no row).</summary>
public sealed record InstanceState(string State, DateTimeOffset ActiveSince, DateTimeOffset? FiredAt, DateTimeOffset StateChangedAt,
    string? LastNotifiedState);

/// <summary>The outcome of one evaluation of one instance.</summary>
public sealed record Transition(string State, DateTimeOffset ActiveSince, DateTimeOffset? FiredAt, DateTimeOffset StateChangedAt,
    string? LastNotifiedState, string? Notify)
{
    public bool IsOk => State == AlertStates.Ok;
}

/// <summary>
/// The per-instance alert state machine (system-design.md section 8, ADR-017). Pure: the
/// evaluator feeds it the previous state and this tick's observation.
/// <list type="bullet">
/// <item>ok → pending when the condition holds; pending → firing once it held for the rule's "for" duration (at once when 0).</item>
/// <item>pending or firing → ok when the condition stops holding.</item>
/// <item>No data: pending goes back to ok; firing becomes no_data (no notification; the "host not reporting" rule covers dead hosts);
/// no_data resolves after <see cref="NoDataExpiry"/>.</item>
/// <item>Notifications: "firing" once per firing period, when not silenced, so a silence that ends while the alert still fires
/// sends it then; "resolved" only after a firing notification went out.</item>
/// </list>
/// </summary>
public static class StateMachine
{
    public static readonly TimeSpan NoDataExpiry = TimeSpan.FromHours(24);

    /// <param name="prev">Null when the instance is ok (no row).</param>
    /// <param name="breached">True or false when there is a value; null when there is no data.</param>
    public static Transition Next(InstanceState? prev, bool? breached, TimeSpan forDuration, DateTimeOffset now, bool silenced)
    {
        var state = prev?.State ?? AlertStates.Ok;
        string next;
        var activeSince = prev?.ActiveSince ?? now;
        var firedAt = prev?.FiredAt;
        switch (breached)
        {
            case true:
                if (state is AlertStates.Firing or AlertStates.NoData && firedAt is not null)
                {
                    next = AlertStates.Firing;
                }
                else
                {
                    if (state != AlertStates.Pending)
                    {
                        activeSince = now;
                    }
                    next = now - activeSince >= forDuration ? AlertStates.Firing : AlertStates.Pending;
                    if (next == AlertStates.Firing)
                    {
                        firedAt = now;
                    }
                }
                break;
            case false:
                next = AlertStates.Ok;
                break;
            default:
                next = state switch
                {
                    AlertStates.Firing => AlertStates.NoData,
                    AlertStates.NoData when prev is not null && now - prev.StateChangedAt >= NoDataExpiry => AlertStates.Ok,
                    AlertStates.NoData => AlertStates.NoData,
                    _ => AlertStates.Ok,
                };
                break;
        }

        var lastNotified = prev?.LastNotifiedState;
        string? notify = null;
        if (next == AlertStates.Firing && lastNotified != AlertStates.Firing && !silenced)
        {
            notify = AlertStates.Firing;
            lastNotified = AlertStates.Firing;
        }
        else if (next == AlertStates.Ok && lastNotified == AlertStates.Firing)
        {
            notify = "resolved";
            lastNotified = null;
        }
        var changedAt = next == state ? prev?.StateChangedAt ?? now : now;
        return new Transition(next, activeSince, next == AlertStates.Ok ? null : firedAt, changedAt, lastNotified, notify);
    }
}
