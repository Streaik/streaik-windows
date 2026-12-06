using System.Text.Json.Serialization;

namespace Streaik.Client;

[Flags, JsonConverter(typeof(JsonStringEnumConverter<InferenceRoute>))]
public enum InferenceRoute
{
    None = 0, Direct = 1, LocalGateway = 2, CloudGateway = 4, LocalAgents = 8, CloudAgents = 16
}

public readonly record struct RouteAvailability(InferenceRoute Configured, InferenceRoute Enabled, InferenceRoute Required)
{
    private const InferenceRoute Primary = InferenceRoute.Direct | InferenceRoute.LocalGateway | InferenceRoute.CloudGateway;

    public static RouteAvailability Resolve(Preferences preferences, bool bundled, bool direct, bool cloudGateway, bool cloudAgents)
    {
        const InferenceRoute local = InferenceRoute.LocalGateway | InferenceRoute.LocalAgents;
        const InferenceRoute cloud = InferenceRoute.CloudGateway | InferenceRoute.CloudAgents;
        var configured = (direct ? InferenceRoute.Direct : InferenceRoute.None)
            | (bundled ? local : InferenceRoute.None)
            | (cloudGateway ? InferenceRoute.CloudGateway : InferenceRoute.None)
            | (cloudAgents ? InferenceRoute.CloudAgents : InferenceRoute.None);
        if ((configured & Primary) == InferenceRoute.None) return default;
        var required = !direct && cloudGateway ? InferenceRoute.CloudGateway : InferenceRoute.None;
        var defaults = bundled ? preferences.BundleRuntime switch
        {
            BundleRuntimeSource.Local => configured & ~cloud,
            BundleRuntimeSource.Hosted => configured & ~local,
            BundleRuntimeSource.Off => configured & ~(local | cloud),
            _ when !preferences.UseBundledRuntimes => configured & ~(local | cloud),
            _ => configured
        } : configured;
        var enabled = configured & ((preferences.EnabledRoutes ?? defaults) | required);
        if ((enabled & Primary) == InferenceRoute.None)
            enabled |= (configured & InferenceRoute.LocalGateway) != 0 ? InferenceRoute.LocalGateway
                : (configured & InferenceRoute.CloudGateway) != 0 ? InferenceRoute.CloudGateway : InferenceRoute.Direct;
        return new(configured, enabled, required);
    }

    public bool Has(InferenceRoute id) => (Enabled & id) != 0;
    public bool CanToggle(InferenceRoute id) => (Configured & id) != 0 && (Required & id) == 0 && (Enabled & Primary) != id;
    public InferenceRoute Toggle(InferenceRoute id, bool enabled) => !CanToggle(id) ? Enabled : enabled ? Enabled | id : Enabled & ~id;

    // Local is the default. A missing or disabled Local route never authorizes a Cloud fallback.
    public InferenceRoute Select(bool bundled, bool preferCloud, ChatTarget target)
    {
        var (local, cloud) = target == ChatTarget.Agents ? (InferenceRoute.LocalAgents, InferenceRoute.CloudAgents)
            : (InferenceRoute.LocalGateway, InferenceRoute.CloudGateway);
        if ((!bundled || preferCloud) && Has(cloud)) return cloud;
        return Has(local) ? local : InferenceRoute.None;
    }

}
