using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace FluxMux.Avalonia.Services;

/// <summary>
/// Server types for local model engines. Used by the settings flags system to determine
/// which settings apply to which server type.
/// </summary>
public enum ServerType
{
    /// <summary>llama-server (.gguf models)</summary>
    LlamaServer,
    /// <summary>Basalt (.basalt models)</summary>
    Basalt,
    /// <summary>Applies to all server types</summary>
    Both
}

/// <summary>
/// Flags system for settings that apply to specific server types.
/// Each setting declares which server type(s) it applies to.
/// </summary>
public static class ServerTypeFlags
{
    /// <summary>
    /// Determines if a setting applies to the current server type.
    /// </summary>
    /// <param name="appliesTo">The server type(s) the setting applies to</param>
    /// <param name="currentServerType">The current server type</param>
    /// <returns>True if the setting applies, false otherwise</returns>
    public static bool AppliesTo(ServerType appliesTo, ServerType currentServerType)
    {
        return appliesTo == ServerType.Both || appliesTo == currentServerType;
    }

    /// <summary>
    /// Gets the current server type based on the model file extension.
    /// </summary>
    /// <param name="modelPath">The model file path</param>
    /// <returns>The server type</returns>
    public static ServerType GetCurrentServerType(string? modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            return ServerType.Both; // Default to Both if unknown
        }

        if (modelPath.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase))
        {
            return ServerType.Basalt;
        }

        if (modelPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            return ServerType.LlamaServer;
        }

        return ServerType.Both; // Unknown extension, assume Both
    }
}

/// <summary>
/// Converter to bind ServerType to IsEnabled in XAML.
/// Converts ServerType to bool based on the current server type.
/// The current server type is passed as a parameter (e.g., "Basalt" or "LlamaServer").
/// </summary>
public class ServerTypeConverter : IValueConverter
{
    public static readonly ServerTypeConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not ServerType appliesTo)
        {
            System.Diagnostics.Debug.WriteLine("[ServerTypeConverter] value is not ServerType: " + (value?.GetType().Name ?? "null"));
            return true; // Default to enabled if not a ServerType
        }

        // Get the current server type from the parameter
        // The parameter should be a string like "Basalt" or "LlamaServer"
        var currentServerType = ServerType.Both; // Default to Both if parameter is null
        if (parameter is string paramStr)
        {
            if (Enum.TryParse<ServerType>(paramStr, out var parsed))
            {
                currentServerType = parsed;
            }
        }

        var result = ServerTypeFlags.AppliesTo(appliesTo, currentServerType);
        System.Diagnostics.Debug.WriteLine($"[ServerTypeConverter] appliesTo={appliesTo}, currentServerType={currentServerType}, result={result}");
        return result;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotImplementedException();
    }
}