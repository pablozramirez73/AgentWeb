namespace AgentWeb;

public partial class MainPage : ContentPage
{
    public MainPage()
    {
        InitializeComponent();
#if IOS || ANDROID
        // Sfondo finché Blazor non disegna: gli stessi colori di wwwroot/ios.css (sul telefono niente viola).
        this.SetAppThemeColor(BackgroundColorProperty, Color.FromArgb("#FFFFFF"), Color.FromArgb("#231C16"));
#endif
    }
}
