using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Streaik.Client;

namespace Streaik.Windows;

internal interface IChatProviderForm
{
    FrameworkElement View { get; }
    JsonObject Draft { get; }
}

internal sealed record ChatProviderFormContext(CatalogItem Model, JsonObject Options, Action Changed,
    CancellationToken Cancellation, ChatProviderSkillCatalog? Skills = null, Action<bool>? SkillBusyChanged = null,
    bool AllowTransientSecrets = true);

internal sealed record ChatProviderSkillCatalog(Func<CancellationToken, Task<IReadOnlyList<LocalSkill>>> Local,
    Func<string?, CancellationToken, Task<CentralSkillPage>>? List, Func<CentralSkill, CancellationToken, Task<JsonObject>>? Prepare);

internal sealed record ChatProviderFormRegistration(string Label, Func<ChatProviderFormContext, IChatProviderForm> Create);

internal static class ChatProviderForms
{
    private static readonly Dictionary<string, ChatProviderFormRegistration> Forms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["openai"] = new("OpenAI", context => new OpenAIChatSettingsForm(context)),
        ["anthropic"] = new("Anthropic", context => new AnthropicChatSettingsForm(context))
    };

    public static ChatProviderFormRegistration? Find(string provider) => Forms.GetValueOrDefault(provider);
}
