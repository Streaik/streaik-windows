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

internal sealed record ChatProviderFormRegistration(string Id, string Label, Func<ChatProviderFormContext, IChatProviderForm> Create);

internal static class ChatProviderForms
{
    private static readonly Dictionary<string, Func<ChatProviderFormContext, IChatProviderForm>> Overrides = new(StringComparer.Ordinal)
    {
        ["forms/abliteration/language.json"] = context => new AbliterationChatSettingsForm(context),
        ["forms/abliteration/language/route/v1/messages.json"] = context => new AbliterationChatSettingsForm(context, messages: true),
        ["forms/openai/language.json"] = context => new OpenAIChatSettingsForm(context),
        ["forms/openai/language/model/gpt-audio-1.5.json"] = context => new OpenAIAudioChatSettingsForm(context),
        ["forms/anthropic/language.json"] = context => new AnthropicChatSettingsForm(context)
    };

    private static string GoogleLabel(string key, string title) => key switch
    {
        "generation_config" => L.Text("Thinking"),
        "thinking_level" => L.Text("Level"),
        "thinking_summaries" => L.Text("Summary"),
        "tools" => L.Text("Tools"),
        "response_format" => L.Text("ResponseFormat"),
        _ => title
    };

    public static ChatProviderFormRegistration? Find(CatalogItem model, string route) => ProviderDirectory.Form(model, "language", route) is { } form
        ? new(form.Id, ProviderDirectory.Find(form.Provider)?.Name ?? form.Provider, context => Overrides.TryGetValue(form.Id, out var create)
            ? create(context)
            : new ProviderSchemaEditor(form.Schema, context.Options, context.Changed,
                fieldLabel: form.Id == "forms/google/language.json" ? GoogleLabel : null))
        : null;
}
