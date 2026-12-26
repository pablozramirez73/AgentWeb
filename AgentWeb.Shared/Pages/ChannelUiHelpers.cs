using AgentWeb.Shared.Workspace;

namespace AgentWeb.Shared.Pages;

internal static class ChannelUiHelpers
{
    public static string Initials(string user)
    {
        var name = user.Split('@')[0];
        var parts = name.Split(['.', '_', '-', ' '], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0][0]}{parts[1][0]}" : name[..Math.Min(2, name.Length)];
    }

    public static string ShortName(string user) => user.Split('@')[0];

    public static string Label(WorkStatus s) => TaskStatusText.Label(s);
}
