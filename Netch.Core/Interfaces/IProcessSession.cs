using Netch.Models;
using Netch.Models.Modes.ProcessMode;

namespace Netch.Interfaces;

public interface IProcessSession
{
    Redirector? CurrentMode { get; }

    bool CanHandleNewProcess(string pattern);

    void ValidateProcessRules(IEnumerable<string> rules);

    void HotReloadRules(HotRuleOverlay overlay);

    void CommitBaseModeUpdate(Redirector updatedBase, IReadOnlyList<HotRuleEntry> saved);

    (ulong Down, ulong Up) GetTrafficBytes();

    string GetConnectionsJson();

    string GetEventsJson();

    bool CloseConnection(ulong id);

    void CloseAllConnections();

    void ClearClosedConnections();

    void ApplyTrackingOptions(bool track, bool unmatched);
}
