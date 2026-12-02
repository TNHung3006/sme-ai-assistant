using SmeAssistant.Modules.AiAgent.Contracts;
using SmeAssistant.Modules.DocumentRag.Contracts;

namespace SmeAssistant.Modules.AiAgent.Plugins;

/// <summary>
/// Collects typed tool outputs produced during a single Copilot turn so the orchestrator can
/// emit SSE events in real time and persist structured artifacts on the assistant ChatMessage.
/// </summary>
public sealed class AgentTurnCollector
{
    private readonly List<CitationDto> _citations = [];
    private readonly HashSet<(Guid DocumentId, int PageNumber, string Excerpt)> _citationKeys = [];
    private readonly List<AgentStreamEvent> _pendingEvents = [];

    public IReadOnlyList<CitationDto> Citations => _citations;
    public TableAndSqlPayload? TableAndSql { get; private set; }
    public ChartSpecPayload? ChartSpec { get; private set; }
    public ProposalPayload? Proposal { get; private set; }

    public void AddCitations(IEnumerable<CitationDto> citations)
    {
        ArgumentNullException.ThrowIfNull(citations);

        var added = false;
        foreach (var citation in citations)
        {
            var key = (citation.DocumentId, citation.PageNumber, citation.Excerpt);
            if (_citationKeys.Add(key))
            {
                _citations.Add(citation);
                added = true;
            }
        }

        if (added)
        {
            _pendingEvents.Add(new AgentStreamEvent(
                AgentStreamEventTypes.Citations,
                new AgentCitationsPayload(_citations.ToList())));
        }
    }

    public void SetTableAndSql(TableAndSqlPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        TableAndSql = payload;
        _pendingEvents.Add(new AgentStreamEvent(AgentStreamEventTypes.TableAndSql, payload));
    }

    public void SetChartSpec(ChartSpecPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ChartSpec = payload;
        _pendingEvents.Add(new AgentStreamEvent(AgentStreamEventTypes.Chart, payload));
    }

    public void SetProposal(ProposalPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        Proposal = payload;
        _pendingEvents.Add(new AgentStreamEvent(AgentStreamEventTypes.Proposal, payload));
    }

    public IReadOnlyList<AgentStreamEvent> DrainPendingEvents()
    {
        if (_pendingEvents.Count == 0)
        {
            return Array.Empty<AgentStreamEvent>();
        }

        var snapshot = _pendingEvents.ToList();
        _pendingEvents.Clear();
        return snapshot;
    }
}
