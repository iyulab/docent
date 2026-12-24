using System.Reflection;

namespace Docent.Core;

/// <summary>
/// Finds the part of docent that lives in a package of its own. A program that does not have the package does without
/// what it brings, and is told its name when it asks for it.
/// </summary>
internal static class Satellite
{
    /// <summary>The one implementation of <typeparamref name="T"/> in the package; null when the program does not have it.</summary>
    public static T? Find<T>(string package)
        where T : class
    {
        Assembly assembly;
        try
        {
            assembly = Assembly.Load(package);
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }

        return (T)Activator.CreateInstance(assembly.GetTypes().Single(t => t.IsClass && typeof(T).IsAssignableFrom(t)), nonPublic: true)!;
    }
}

/// <summary>Implemented by the package that runs an instance inside the process.</summary>
internal interface IEngine
{
    Task<IDocentInstance> OpenAsync(string connectionString, CancellationToken ct);
}
