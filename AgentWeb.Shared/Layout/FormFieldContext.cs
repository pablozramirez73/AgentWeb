namespace AgentWeb.Shared.Layout;

public sealed record FormFieldContext(
    string InputId,
    string? HelpId,
    string? ErrorId,
    string? DescribedById,
    bool IsInvalid,
    bool IsRequired)
{
    public string? AriaInvalid => IsInvalid ? "true" : null;
    public string? AriaRequired => IsRequired ? "true" : null;
}
