using Microsoft.Extensions.Options;

namespace Pen.Proxy.Configuration;

/// <summary>Checks <see cref="ProxyOptions"/> against its data annotations, through the source generator.</summary>
[OptionsValidator]
internal sealed partial class ProxyOptionsValidator : IValidateOptions<ProxyOptions>;
