namespace Spirectl.Sts2.Core.SceneInspection;

internal static class Sts2ShaderVectorArray
{
    internal static double[]? Flatten(
        int count,
        int stride,
        Func<int, (double X, double Y, double Z, double W)?> readElement)
    {
        var flat = new double[checked(count * stride)];
        for (var i = 0; i < count; i++)
        {
            if (readElement(i) is not { } vector)
            {
                return null;
            }

            var offset = i * stride;
            flat[offset] = vector.X;
            flat[offset + 1] = vector.Y;
            if (stride >= 3)
            {
                flat[offset + 2] = vector.Z;
            }
            if (stride == 4)
            {
                flat[offset + 3] = vector.W;
            }
        }

        return Array.TrueForAll(flat, double.IsFinite) ? flat : null;
    }
}
