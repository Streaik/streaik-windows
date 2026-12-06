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
    public InferenceRoute AgentDirectoryRoute { get; init; }

    public static RouteAvailability Resolve(Preferences preferences, bool bundled, bool direct, bool cloudGateway, bool cloudAgents)
    {
        if (bundled) return BundleRouteAvailability.Resolve(preferences, direct, cloudGateway, cloudAgents).ToInferenceRoutes(cloudGateway, cloudAgents);
        var configured = (direct ? InferenceRoute.Direct : InferenceRoute.None)
            | (cloudGateway ? InferenceRoute.CloudGateway : InferenceRoute.None)
            | (cloudAgents ? InferenceRoute.CloudAgents : InferenceRoute.None);
        if ((configured & Primary) == InferenceRoute.None) return default;
        var required = !direct && cloudGateway ? InferenceRoute.CloudGateway : InferenceRoute.None;
        var enabled = configured & ((preferences.EnabledRoutes ?? configured) | required);
        if ((enabled & Primary) == InferenceRoute.None)
            enabled |= cloudGateway ? InferenceRoute.CloudGateway : InferenceRoute.Direct;
        return new(configured, enabled, required) { AgentDirectoryRoute = configured & InferenceRoute.CloudAgents };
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

[Flags, JsonConverter(typeof(JsonStringEnumConverter<BundleRoute>))]
public enum BundleRoute { None = 0, Direct = 1, Local = 2, Cloud = 4, Agents = 8 }

public readonly record struct BundleRouteAvailability(BundleRoute Configured, BundleRoute Enabled, BundleRoute Primary)
{
    public static BundleRouteAvailability Resolve(Preferences preferences, bool direct, bool cloudGateway, bool cloudAgents)
    {
        var configured = BundleRoute.Local | BundleRoute.Agents | (direct ? BundleRoute.Direct : BundleRoute.None)
            | (cloudGateway || cloudAgents ? BundleRoute.Cloud : BundleRoute.None);
        var primary = (configured & (BundleRoute.Direct | BundleRoute.Local)) | (cloudGateway ? BundleRoute.Cloud : BundleRoute.None);
        var enabled = configured & (preferences.EnabledBundleRoutes ?? Migrate());
        if ((enabled & primary) == 0) enabled |= BundleRoute.Local;
        return new(configured, enabled, primary);

        BundleRoute Migrate()
        {
            if (preferences.EnabledRoutes is { } previous)
            {
                // When both Cloud services exist, honor the Gateway opt-out rather than enabling it implicitly.
                var cloud = cloudGateway ? InferenceRoute.CloudGateway : InferenceRoute.CloudAgents;
                var agents = InferenceRoute.LocalAgents | (cloudAgents ? InferenceRoute.CloudAgents : InferenceRoute.None);
                return ((previous & InferenceRoute.Direct) != 0 ? BundleRoute.Direct : BundleRoute.None)
                    | ((previous & InferenceRoute.LocalGateway) != 0 ? BundleRoute.Local : BundleRoute.None)
                    | ((previous & cloud) != 0 ? BundleRoute.Cloud : BundleRoute.None)
                    | ((previous & agents) != 0 ? BundleRoute.Agents : BundleRoute.None);
            }

            return preferences.BundleRuntime switch
            {
                BundleRuntimeSource.Local => configured & ~BundleRoute.Cloud,
                BundleRuntimeSource.Hosted => configured & ~BundleRoute.Local,
                BundleRuntimeSource.Off => configured & ~(BundleRoute.Local | BundleRoute.Cloud | BundleRoute.Agents),
                _ when !preferences.UseBundledRuntimes => configured & ~(BundleRoute.Local | BundleRoute.Cloud | BundleRoute.Agents),
                _ => configured
            };
        }
    }

    public bool Has(BundleRoute route) => (Enabled & route) != 0;
    public bool CanToggle(BundleRoute route) => (Configured & route) != 0 && (Enabled & Primary) != route;
    public BundleRoute Toggle(BundleRoute route, bool enabled) => !CanToggle(route) ? Enabled : enabled ? Enabled | route : Enabled & ~route;

    internal RouteAvailability ToInferenceRoutes(bool cloudGateway, bool cloudAgents)
    {
        var configured = InferenceRoute.LocalGateway | InferenceRoute.LocalAgents
            | ((Configured & BundleRoute.Direct) != 0 ? InferenceRoute.Direct : InferenceRoute.None)
            | (cloudGateway ? InferenceRoute.CloudGateway : InferenceRoute.None)
            | (cloudAgents ? InferenceRoute.CloudAgents : InferenceRoute.None);
        var enabled = (Has(BundleRoute.Direct) ? InferenceRoute.Direct : InferenceRoute.None)
            | (Has(BundleRoute.Local) ? InferenceRoute.LocalGateway : InferenceRoute.None)
            | (Has(BundleRoute.Cloud) ? configured & InferenceRoute.CloudGateway : InferenceRoute.None);
        if (Has(BundleRoute.Agents))
        {
            if (Has(BundleRoute.Local)) enabled |= InferenceRoute.LocalAgents;
            if (Has(BundleRoute.Cloud) && cloudAgents) enabled |= InferenceRoute.CloudAgents;
        }
        return new(configured, enabled, InferenceRoute.None)
        {
            AgentDirectoryRoute = Has(BundleRoute.Cloud) && cloudAgents ? InferenceRoute.CloudAgents
                : Has(BundleRoute.Local) ? InferenceRoute.LocalAgents : InferenceRoute.None
        };
    }
}
