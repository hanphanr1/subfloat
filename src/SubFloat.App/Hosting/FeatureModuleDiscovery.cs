using System.Reflection;

namespace SubFloat.App.Hosting;

/// <summary>Finds and instantiates <see cref="IFeatureModule"/> implementations by reflection.</summary>
public static class FeatureModuleDiscovery
{
    /// <summary>
    /// Every concrete, non-generic, top-level class in <paramref name="assembly"/> that implements
    /// <see cref="IFeatureModule"/>, public or not, ordered by full type name.
    /// </summary>
    /// <exception cref="InvalidOperationException">A module has no parameterless constructor.</exception>
    public static IReadOnlyList<IFeatureModule> Discover(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return Discover(assembly.GetTypes().Where(static t => !t.IsNested));
    }

    /// <summary>The modules among <paramref name="types"/>; other types are ignored.</summary>
    /// <exception cref="InvalidOperationException">A module has no parameterless constructor.</exception>
    public static IReadOnlyList<IFeatureModule> Discover(IEnumerable<Type> types)
    {
        ArgumentNullException.ThrowIfNull(types);

        var modules = new List<IFeatureModule>();
        foreach (Type type in types.Where(IsModule).OrderBy(static t => t.FullName, StringComparer.Ordinal))
        {
            ConstructorInfo? constructor = type.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes);
            if (constructor is null)
            {
                throw new InvalidOperationException(
                    $"Feature module {type.FullName} needs a parameterless constructor; take dependencies in its services instead.");
            }

            modules.Add((IFeatureModule)constructor.Invoke(null));
        }

        return modules;
    }

    private static bool IsModule(Type type) =>
        type is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false }
        && typeof(IFeatureModule).IsAssignableFrom(type);
}
