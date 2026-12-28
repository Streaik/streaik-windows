using Streaik.Client;

namespace Streaik.Windows;

internal static class ChatProviderToolLabels
{
    public static string Caption(NativeToolBadge badge)
    {
        if (badge.NativeType is not { } type) return badge.Label ?? L.Text("Tool");
        var resource = (badge.Provider == "anthropic" ? AnthropicChatSettingsForm.ToolTitleKey(type) : null) ?? type switch
        {
            "web_search" or "web_search_preview" => "WebSearch",
            "image_generation" => "ImageGeneration",
            "clock" => "Clock",
            "tool_search" => "ToolSearch",
            "video_read" => "VideoRead",
            "programmatic_tool_calling" => "ToolsByCode",
            "code_interpreter" => "CodeInterpreter",
            "shell" => "Shell",
            "apply_patch" => "TextEditor",
            "file_search" => "FileSearch",
            _ => null
        };
        return L.TryText(resource) ?? type;
    }
}
