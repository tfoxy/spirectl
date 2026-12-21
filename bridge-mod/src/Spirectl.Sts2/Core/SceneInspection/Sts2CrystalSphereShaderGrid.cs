namespace Spirectl.Sts2.Core.SceneInspection;

internal static class Sts2CrystalSphereShaderGrid
{
    internal const string Name = "gridFadeParams";
    internal const string Kind = "vector3Array";
    // The shader declares an 11 × 11 grid of triples. Zero timestamps leave the cover opaque.
    private const int ComponentCount = 11 * 11 * 3;
    private static readonly IReadOnlyList<double> Covered = Array.AsReadOnly(new double[ComponentCount]);

    internal static IReadOnlyList<RuntimeSceneShaderParamSnapshot> Initialize(
        IReadOnlyList<RuntimeSceneShaderParamSnapshot>? parameters)
    {
        var grid = parameters?.FirstOrDefault(parameter => parameter.Name == Name && parameter.Kind == Kind);
        return Apply(parameters, grid?.NumberArray);
    }

    // Always carry the uniform, including a covered replacement if a previously valid grid becomes unreadable.
    // Keep the original list on equal values so a notification alone does not cause a delta.
    internal static IReadOnlyList<RuntimeSceneShaderParamSnapshot> Apply(
        IReadOnlyList<RuntimeSceneShaderParamSnapshot>? parameters,
        IReadOnlyList<double>? values)
    {
        var grid = values is { Count: ComponentCount } && values.All(double.IsFinite) ? values : Covered;
        if (parameters is null)
        {
            return [new(Name, Kind, NumberArray: grid)];
        }

        for (var i = 0; i < parameters.Count; i++)
        {
            var previous = parameters[i];
            if (previous.Name != Name)
            {
                continue;
            }
            if (previous.Kind == Kind && previous.NumberArray is { } prior && prior.SequenceEqual(grid))
            {
                return parameters;
            }

            var updated = parameters.ToArray();
            updated[i] = new(Name, Kind, NumberArray: grid);
            return updated;
        }

        return [.. parameters, new(Name, Kind, NumberArray: grid)];
    }
}
