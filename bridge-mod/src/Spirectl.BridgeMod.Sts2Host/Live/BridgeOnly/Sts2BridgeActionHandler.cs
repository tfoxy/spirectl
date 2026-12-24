using Spirectl.Sts2.Core.Actions;
using Spirectl.Sts2.Embedding;

namespace Spirectl.Sts2.Live;

/// <summary>Bridge-only router for explicit development verbs; embedded runtime exposes reusable actions only.</summary>
public sealed class Sts2BridgeActionHandler(IActionHandler reusable, IActionHandler development)
    : IActionHandler, IInjectedInputControlSource
{
    public void CancelInjectedInput() => (reusable as IInjectedInputControlSource)?.CancelInjectedInput();

    public ActionExecutionResult Execute(SemanticActionRequest request)
        => IsDevelopment(request.Kind) ? development.Execute(request) : reusable.Execute(request);

    private static bool IsDevelopment(SemanticActionKind kind) => kind is
        SemanticActionKind.DebugApplyGodMode or SemanticActionKind.DebugSetSeed or SemanticActionKind.DebugStartRun or
        SemanticActionKind.DebugAdvance or SemanticActionKind.DebugPlayCombat or SemanticActionKind.DebugTravel or
        SemanticActionKind.DebugResolveEvent or SemanticActionKind.DebugOpenShop or SemanticActionKind.DebugUsePotions or
        SemanticActionKind.DebugSpeedFast or SemanticActionKind.Heal or SemanticActionKind.Tutorials or SemanticActionKind.AutoSlay;
}
