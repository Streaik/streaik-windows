# Windows provider directory and chat checks

The provider directory is bundled in `Streaik.Client`. It is a display-only projection of the Streaik catalog: browsing it neither discovers live models nor configures access. Models and agents are still discovered from the selected connection. Without a key, sign-in, or a running service, open **More pages → Providers → Open Providers** to browse or search the full bundled directory.

## Refresh the snapshot

With a reviewed `streaik-catalog` checkout next to `streaik-windows`, run these commands from `streaik-windows`:

```powershell
node tools/update-provider-directory.mjs
node tools/update-provider-directory.mjs --check
dotnet run --project tests/Streaik.Client.Tests
```

The updater verifies the indexed provider records against the source manifest and records its SHA-256 in the snapshot. Review and commit the generated JSON. Normal Windows builds and publishes need neither the sibling checkout nor Node. The output contains public homepage origins, but no artwork, route configuration, or credentials.

Provider/model cards and reply headers use Google’s favicon service, like Streaik Web. Only the public provider homepage origin is used for the lookup. Offline, the directory is still browsable: cards show initials and replies keep the full model ID. The full ID also remains available in the abbreviated label’s tooltip. Old replies without per-turn identity still show **Assistant**.

## Windows smoke checklist

- In Cloud BYOK, Bundled BYOK with its runtimes disabled, and Entra before sign-in, open **Providers** and search by name and ID (for example, **Fireworks AI** and **fireworks**). Check zero results and clear the search to return to the full list. **Models** should not show unconfigured models.
- With an OpenAI model selected in Model chat, open **Chat settings → OpenAI**. Edit a value and cancel, then reopen and check it did not change. Edit again and save, reopen to check the saved value, then reset and save. Switch to a non-OpenAI model and check the provider tab is absent; switch back on Chat Completions and check the tab stays visible with a route hint. The interactive [provider form smoke test](../tests/Streaik.Windows.ProviderSettingsSmoke/Streaik.Windows.ProviderSettingsSmoke.csproj) covers the 16 cards, native values, draft isolation, theme, focus, and responsive layout without credentials.
- At narrow and wide widths, open **Providers** and **Models** with history open and closed. Verify the card grid is centered in the remaining content area, reflows to fewer columns, and can be searched and scrolled with the keyboard. Check **Details** and confirm **Start chat** appears only on compatible models. Check that the headings and expandable sections on **Skills**, **Model Context**, **Speech**, and **Transcriptions** use the same centered column.
- In a connected session, send from two models in the same conversation and reopen it. Confirm user messages hug the right and assistant replies start at the left, each with its own saved model ID. Check the icon and tooltip in light/dark mode and check layout and text in Windows contrast themes.
- Open **Context** from a new and an existing chat. Check the **System** and **User** tabs. An idle preview should use the time when opened; one opened while streaming should show the context captured for that request. Check the user tab with and without a signed-in Microsoft account. On the Agents route both tabs should explain why context is omitted.
- Stream a reply with a heading, list, quote, fenced code, and an image reference. Text should stream immediately and format when finished, without fetching the image. **Copy reply** should copy the original text; **Paste into prompt** should replace selected text or insert at the caret without sending. Stop after some text arrives and confirm the partial reply remains plain text and can be copied. While a long reply streams, scroll away from the bottom and verify the transcript does not jump to the latest text.
