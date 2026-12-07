using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;

namespace Pen.Proxy.Configuration;

/// <summary>Reads proxy.json into validated <see cref="ProxyOptions"/>.</summary>
internal static class ProxyOptionsLoader
{
    /// <summary>The environment variable that names proxy.json.</summary>
    public const string PathVariable = "PEN_PROXY_CONFIG";

    /// <summary>Where proxy.json is when <see cref="PathVariable"/> is unset or empty.</summary>
    public const string DefaultPath = "/etc/pen-proxy/proxy.json";

    /// <summary>Parses as the JSON configuration provider does.</summary>
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>Chooses proxy.json's path from the value of <see cref="PathVariable"/>.</summary>
    /// <param name="fromEnvironment">The variable's value, or null when it's unset.</param>
    /// <returns>The variable's value, or <see cref="DefaultPath"/> when it's unset or empty.</returns>
    public static string ResolvePath(string? fromEnvironment) =>
        string.IsNullOrEmpty(fromEnvironment) ? DefaultPath : fromEnvironment;

    /// <summary>Reads, binds and validates the options in the file at <paramref name="path"/>.</summary>
    /// <param name="path">proxy.json's absolute path.</param>
    /// <returns>The options, with defaults for the settings the file leaves out.</returns>
    /// <exception cref="ProxyConfigurationException">The file can't be read, isn't JSON, has a key no option
    /// declares, has a value of the wrong type or shape, or fails validation.</exception>
    public static ProxyOptions Load(string path)
    {
        IConfigurationRoot configuration;
        JsonDocument document;
        try
        {
            var bytes = File.ReadAllBytes(path);
            // The configuration parser refuses repeated keys and a root that isn't an object, so the document is
            // parsed only once the configuration is built, with the parser's own leniency.
            using (var stream = new MemoryStream(bytes, writable: false))
                configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
            document = JsonDocument.Parse(bytes, DocumentOptions);
        }
        // Exception messages are resource keys in the published build (UseSystemResourceKeys), so the common
        // failures are worded here.
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ProxyConfigurationException($"can't read {path}: no such file", ex);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && Directory.Exists(path))
        {
            throw new ProxyConfigurationException($"can't read {path}: it's a directory", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new ProxyConfigurationException($"can't read {path}: permission denied", ex);
        }
        catch (IOException ex)
        {
            // On Unix the code is the errno.
            throw new ProxyConfigurationException($"can't read {path}: I/O error (code {ex.HResult})", ex);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidDataException)
        {
            throw new ProxyConfigurationException(DescribeInvalidJson(path, ex), ex);
        }

        using (document)
            RejectMisshapenValues(path, document.RootElement, ProxyOptionsShape.Default.ProxyOptions);
        ProxyOptions? options;
        try
        {
            options = configuration.Get<ProxyOptions>(binder => binder.ErrorOnUnknownConfiguration = true);
        }
        catch (InvalidOperationException ex)
        {
            throw new ProxyConfigurationException($"invalid {path}: {ex.Message}", ex);
        }

        // An empty object binds to nothing: every setting keeps its default.
        options ??= new ProxyOptions();
        var result = new ProxyOptionsValidator().Validate(null, options);
        if (result.Failed)
            throw new ProxyConfigurationException($"invalid {path}: {result.FailureMessage}");
        if (options.ShutdownTimeout < TimeSpan.Zero || options.ShutdownTimeout > ProxyOptions.MaxShutdownTimeout)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: ShutdownTimeout must be from 00:00:00 to {ProxyOptions.MaxShutdownTimeout}");
        }
        CheckSocketPath(path, options.Control.SocketPath);
        return options;
    }

    /// <summary>Refuses JSON whose kind doesn't match the options' shape, at any depth: a value where an object or
    /// a list belongs, an object or a list where a value belongs, and null anywhere.</summary>
    /// <remarks>The binder silently keeps the defaults for such a setting, even with
    /// <c>ErrorOnUnknownConfiguration</c>, and configuration can't tell <c>[]</c> from <c>""</c>, so the walk reads
    /// the JSON itself. Keys the options don't declare are left for the binder to report.</remarks>
    /// <param name="path">proxy.json's path, for the message.</param>
    /// <param name="root">proxy.json's root object.</param>
    /// <param name="shape">The shape of the options <paramref name="root"/> binds to.</param>
    /// <exception cref="ProxyConfigurationException">A setting's JSON has the wrong kind.</exception>
    internal static void RejectMisshapenValues(string path, JsonElement root, JsonTypeInfo shape) =>
        RejectMisshapenMembers(path, root, shape, prefix: null);

    /// <summary>Checks each member of <paramref name="element"/>, an object, against <paramref name="shape"/>.
    /// </summary>
    /// <remarks><paramref name="prefix"/> is <paramref name="element"/>'s configuration path, or null at the root.
    /// </remarks>
    private static void RejectMisshapenMembers(string path, JsonElement element, JsonTypeInfo shape, string? prefix)
    {
        foreach (var member in element.EnumerateObject())
        {
            if (FindChildShape(shape, member.Name) is { } memberShape)
                RejectMisshapenValue(path, member.Value, memberShape, Join(prefix, member.Name));
        }
    }

    /// <summary>Checks that <paramref name="value"/> has the kind <paramref name="shape"/> expects, then its
    /// members or elements.</summary>
    /// <remarks><paramref name="key"/> is <paramref name="value"/>'s configuration path, for the message.</remarks>
    private static void RejectMisshapenValue(string path, JsonElement value, JsonTypeInfo shape, string key)
    {
        if (value.ValueKind is JsonValueKind.Null)
            throw new ProxyConfigurationException($"invalid {path}: {key} must not be null");
        switch (shape.Kind)
        {
            case JsonTypeInfoKind.None:
                if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    throw new ProxyConfigurationException($"invalid {path}: {key} must be a value");
                return;
            case JsonTypeInfoKind.Enumerable:
                if (value.ValueKind is not JsonValueKind.Array)
                    throw new ProxyConfigurationException($"invalid {path}: {key} must be a list");
                if (shape.ElementType is not { } elementType)
                    return;
                var elementShape = shape.Options.GetTypeInfo(elementType);
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    var itemKey = Join(key, index.ToString(CultureInfo.InvariantCulture));
                    RejectMisshapenValue(path, item, elementShape, itemKey);
                    index++;
                }
                return;
            default:
                if (value.ValueKind is not JsonValueKind.Object)
                    throw new ProxyConfigurationException($"invalid {path}: {key} must be an object");
                RejectMisshapenMembers(path, value, shape, key);
                return;
        }
    }

    private static string Join(string? prefix, string key) =>
        prefix is null ? key : ConfigurationPath.Combine(prefix, key);

    /// <summary>Finds the shape of <paramref name="shape"/>'s member or element named <paramref name="key"/>.
    /// </summary>
    /// <returns>The member's shape, or null when <paramref name="shape"/> declares no such member.</returns>
    private static JsonTypeInfo? FindChildShape(JsonTypeInfo shape, string key)
    {
        switch (shape.Kind)
        {
            case JsonTypeInfoKind.Object:
                foreach (var property in shape.Properties)
                {
                    // Configuration keys are case-insensitive, as the binder matches them.
                    if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                        return shape.Options.GetTypeInfo(property.PropertyType);
                }
                return null;
            case JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary when shape.ElementType is { } element:
                return shape.Options.GetTypeInfo(element);
            default:
                return null;
        }
    }

    /// <summary>Checks that the control socket's path is absolute and fits a Unix socket address.</summary>
    /// <exception cref="ProxyConfigurationException">It doesn't.</exception>
    private static void CheckSocketPath(string path, string socketPath)
    {
        if (!Path.IsPathFullyQualified(socketPath))
            throw new ProxyConfigurationException($"invalid {path}: Control:SocketPath must be an absolute path");
        if (Encoding.UTF8.GetByteCount(socketPath) > ControlOptions.MaxSocketPathBytes)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: Control:SocketPath must be at most {ControlOptions.MaxSocketPathBytes} bytes");
        }
    }

    /// <summary>Words why <paramref name="path"/> isn't usable JSON, naming the line of a syntax error.</summary>
    private static string DescribeInvalidJson(string path, Exception ex)
    {
        // The configuration parser wraps the reader's JsonException in a FormatException.
        var syntaxError = ex as JsonException ?? ex.InnerException as JsonException;
        return syntaxError?.LineNumber is { } line
            ? $"{path} isn't valid JSON at line {line + 1}"
            : $"{path} isn't valid JSON: it must be one object, with no key repeated";
    }
}
