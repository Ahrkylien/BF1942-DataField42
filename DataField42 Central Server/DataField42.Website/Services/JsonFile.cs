using System.Text.Json;

namespace DataField42.Website.Services;

/// <summary>
/// A value that is kept in a JSON file, so that it survives a restart of the site. The site runs on without the file:
/// one that cannot be read counts as empty and one that cannot be written is left as it was, both with a warning in the log.
/// </summary>
public sealed class JsonFile<T>(string path, ILogger logger) where T : class, new()
{
    private volatile T _value = Load(path, logger);

    public T Value => _value;

    public void Save(T value)
    {
        _value = value;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // Written beside the file and then moved over it, so that stopping the site halfway does not leave half a file.
            var newPath = path + ".new";
            File.WriteAllText(newPath, JsonSerializer.Serialize(value));
            File.Move(newPath, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not write {Path}", path);
        }
    }

    private static T Load(string path, ILogger logger)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? new T() : new T();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Could not read {Path}; starting empty", path);
            return new T();
        }
    }
}
