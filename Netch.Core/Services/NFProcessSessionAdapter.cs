using Netch.Controllers;
using Netch.Interfaces;
using Netch.Models;
using Netch.Models.Modes.ProcessMode;

namespace Netch.Services;

internal sealed class NFProcessSessionAdapter : IProcessSession
{
    private readonly NFController _controller;
    private readonly Func<ulong> _getEventCursor;

    public NFProcessSessionAdapter(NFController controller, Func<ulong> getEventCursor)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _getEventCursor = getEventCursor ?? throw new ArgumentNullException(nameof(getEventCursor));
    }

    public Redirector? CurrentMode => _controller.CurrentMode;

    public bool CanHandleNewProcess(string pattern) => _controller.CanHandleNewProcess(pattern);

    public void ValidateProcessRules(IEnumerable<string> rules) => NFController.ValidateProcessRules(rules);

    public void HotReloadRules(HotRuleOverlay overlay) => _controller.HotReloadRules(overlay);

    public void CommitBaseModeUpdate(Redirector updatedBase, IReadOnlyList<HotRuleEntry> saved) =>
        _controller.CommitBaseModeUpdate(updatedBase, saved);

    public (ulong Down, ulong Up) GetTrafficBytes() => Interops.Redirector.GetTrafficBytes();

    public string GetConnectionsJson() => Interops.Redirector.GetConnectionsJson();

    public string GetEventsJson() => Interops.Redirector.DrainConnectionEventsJson(_getEventCursor());

    public bool CloseConnection(ulong id) => Interops.Redirector.CloseConnection(id);

    public void CloseAllConnections() => Interops.Redirector.CloseAllConnections();

    public void ClearClosedConnections() => Interops.Redirector.ClearClosedConnections();

    public void ApplyTrackingOptions(bool track, bool unmatched) =>
        NFController.ApplyTrackingOptions(track, unmatched);
}
