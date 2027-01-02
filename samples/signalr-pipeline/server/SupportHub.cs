using Generated.Support;
using Microsoft.AspNetCore.SignalR;

namespace ValIO.Samples.SignalR;

/// <summary>Implements the generated contract for the local round-trip probe.</summary>
public sealed class SupportHub : SupportHubBase
{
    /// <inheritdoc />
    /// <exception cref="HubException">The probe uses an empty identifier to exercise the rejection path.</exception>
    public override async Task<RealtimeResult> SubscribeTicket(Guid ticketId)
    {
        if (ticketId == Guid.Empty)
            throw new HubException("private-rejection-marker");
        await Clients.Caller.SupportChanged(new SupportChanged { VisibleSequence = "9007199254740993" }, null);
        return new RealtimeResult { Succeeded = true };
    }

    /// <inheritdoc />
    public override Task Heartbeat() => Clients.Caller.WalletChanged();
}
