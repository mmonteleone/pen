using Microsoft.Extensions.Hosting;

namespace Pen.Proxy.Hosting;

/// <summary>A part of pen-proxy that proxy.json can turn on, with the registration that adds its services.</summary>
/// <param name="Name">The name proxy.json's <c>Features</c> list uses.</param>
/// <param name="Components">The readiness components the feature reports; pen-proxy isn't ready until each has
/// reported ready.</param>
/// <param name="Register">The feature's registration extension, such as <c>AddEgressProxy</c>.</param>
internal sealed record ProxyFeature(
    string Name, IReadOnlyList<string> Components, Action<IHostApplicationBuilder> Register);
