using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Streaik.Client;

namespace Streaik.Windows;

internal interface IChatProviderForm
{
    FrameworkElement View { get; }
    JsonObject Draft { get; }
    void Refresh() { }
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
        ["forms/openai/language.json"] = context => new OpenAIChatSettingsForm(context),
        ["forms/anthropic/language.json"] = context => new AnthropicChatSettingsForm(context)
    };

    public static ChatProviderFormRegistration? Find(CatalogItem model, string route) => ProviderDirectory.Form(model, "language", route) is { } form
        ? new(form.Id, ProviderDirectory.Find(form.Provider)?.Name ?? form.Provider, context =>
        {
            if (!Overrides.TryGetValue(form.Id, out var create)) return new ProviderSchemaEditor(form.Schema, context.Options, context.Changed);
            var native = new Expander { Header = "Native options", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var editor = create(context with { Changed = () => { native.IsExpanded = false; context.Changed(); } });
            native.Expanding += (_, _) => native.Content = new ProviderSchemaEditor(form.Schema, editor.Draft, () =>
            {
                editor.Refresh();
                context.Changed();
            }, editDraft: true).View;
            ((StackPanel)editor.View).Children.Add(native);
            return editor;
        }) : null;
}
