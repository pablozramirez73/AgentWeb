namespace AgentWeb;

public partial class MainPage : ContentPage
{
    public MainPage()
    {
        InitializeComponent();
#if IOS
        // Sfondo finché Blazor non disegna: gli stessi colori di wwwroot/ios.css (sull'iPhone niente viola).
        this.SetAppThemeColor(BackgroundColorProperty, Color.FromArgb("#FFFFFF"), Color.FromArgb("#231C16"));
#endif
    }
}
