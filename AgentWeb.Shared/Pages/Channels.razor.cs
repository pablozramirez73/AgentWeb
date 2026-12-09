using System.Text.RegularExpressions;

namespace AgentWeb.Shared.Pages;

// Parte C# di Channels.razor: [GeneratedRegex] sta qui perché il generatore di regex non vede sempre
// il codice prodotto dal generatore Razor (dipende dall'ordine dei generatori).
public partial class Channels
{
    // "@nome" in fondo al testo che si sta scrivendo: la menzione da completare.
    [GeneratedRegex(@"(?<![\p{L}\p{N}_.])@([\p{L}\p{N}_-]*)$")]
    private static partial Regex MentionTail();
}
