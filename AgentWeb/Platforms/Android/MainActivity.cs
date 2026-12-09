using Android.App;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using AndroidX.Core.View;

namespace AgentWeb;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    // Stessi colori di sfondo di wwwroot/ios.css (tema chiaro / scuro), come lo sfondo di MainPage.
    static readonly Android.Graphics.Color LightBackground = Android.Graphics.Color.ParseColor("#FFFFFF");
    static readonly Android.Graphics.Color DarkBackground = Android.Graphics.Color.ParseColor("#231C16");

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // Finché la pagina non comunica il suo tema (AppRoot.ThemeApplied) si segue quello del sistema.
        var systemDark = (Resources?.Configuration?.UiMode & UiMode.NightMask) == UiMode.NightYes;
        ApplySystemBars(this, systemDark);
        if (ME.Pushy.Sdk.Pushy.IsRegistered(this)) ME.Pushy.Sdk.Pushy.Listen(this); // il servizio di Pushy riparte se Android l'ha fermato
    }

    // Chiamato da AppRoot con il tema effettivo della pagina (scelta in Aspetto o sistema), sul thread principale.
    public static void ApplySystemBars(bool dark)
    {
        if (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity is { } activity) ApplySystemBars(activity, dark);
    }

    // Icone di stato e navigazione scure sulla pagina chiara e chiare su quella scura (altrimenti orologio e batteria
    // spariscono), e sotto la barra di navigazione lo stesso sfondo della pagina invece del grigio di sistema.
    static void ApplySystemBars(Activity activity, bool dark)
    {
        if (activity.Window is not { } window) return;
        window.DecorView.SetBackgroundColor(dark ? DarkBackground : LightBackground);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q) window.NavigationBarContrastEnforced = false;
        var bars = WindowCompat.GetInsetsController(window, window.DecorView);
        bars.AppearanceLightStatusBars = !dark;
        bars.AppearanceLightNavigationBars = !dark;
    }
}
