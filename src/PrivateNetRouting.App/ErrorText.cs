using PrivateNetRouting.App.Localization;
using PrivateNetRouting.Core.Chain;
using PrivateNetRouting.Core.Configuration;
using PrivateNetRouting.Core.Net.Proxy;

namespace PrivateNetRouting.App;

/// <summary>
/// The frequent causes of a failed bring-up in the words of the UI language. Core texts stay
/// English by contract (the log and the CLI carry them), so any other failure is shown verbatim.
/// </summary>
internal static class ErrorText
{
    public static string For(Exception error, AppConfig config) => error switch
    {
        ChainException { InnerException: PortTakenException taken } => Loc.F("Main.Chain.Error.PortTakenFmt", taken.Port),
        ChainException { Component: "egress" } => Loc.F("Main.Chain.Error.EgressFmt", Upstream(config)),
        ChainException { Component: "health" } => Loc.F("Main.Chain.Error.HealthFmt", config.ForwardProxy.HealthCheckHost),
        _ => error.Message,
    };

    /// <summary>The address alone: the user name and the password stay out of an error line.</summary>
    private static string Upstream(AppConfig config) =>
        config.Chain.EffectiveMode == ChainMode.Http ? config.Chain.Http.Upstream : config.Chain.Socks5.Upstream;
}
