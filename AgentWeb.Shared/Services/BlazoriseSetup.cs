using Blazorise;
using Blazorise.Bootstrap5;
using Blazorise.Icons.Lucide;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWeb.Shared.Services;

// Blazorise per tutti gli host della UI (server, browser WebAssembly, app MAUI): stessa registrazione ovunque.
// Provider Bootstrap 5: i componenti producono markup Bootstrap (btn, form-select, form-switch…) che app.css
// già rimappa sui token del design system. Icone Lucide: tratto lineare come gli SVG dell'app.
//
// Licenza: Blazorise 2.x è commerciale. Senza ProductToken gira in "valutazione gratuita" (pulsante fisso in basso
// a destra e limiti: Chart 10 punti, DataGrid/Autocomplete 1000 righe). Il token va in configurazione
// (Blazorise:ProductToken, variabile d'ambiente Blazorise__ProductToken), mai nel repository.
public static class BlazoriseSetup
{
    public const string ProductTokenKey = "Blazorise:ProductToken";

    public static IServiceCollection AddAgentWebBlazorise(this IServiceCollection services, string? productToken)
    {
        services
            .AddBlazorise(o =>
            {
                o.Immediate = true; // come i @bind:event="oninput" già usati nelle pagine
                if (!string.IsNullOrWhiteSpace(productToken)) o.ProductToken = productToken;
                o.ProductAssembly = typeof(Routes).Assembly; // licenza Indie: l'assembly registrato è AgentWeb.Shared
            })
            .AddBootstrap5Providers()
            .AddLucideIcons();
        return services;
    }
}
