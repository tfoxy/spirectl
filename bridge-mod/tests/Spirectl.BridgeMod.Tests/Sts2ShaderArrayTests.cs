using Spirectl.Sts2.Core.SceneInspection;
using Xunit;

namespace Spirectl.BridgeMod.Tests;

public sealed class Sts2ShaderArrayTests
{
    [Theory]
    [InlineData(2, new double[] { 1, 2, 5, 6 })]
    [InlineData(3, new double[] { 1, 2, 3, 5, 6, 7 })]
    [InlineData(4, new double[] { 1, 2, 3, 4, 5, 6, 7, 8 })]
    public void FlattenPreservesVectorStrideAndElementOrder(int stride, double[] expected)
    {
        var actual = Sts2ShaderVectorArray.Flatten(2, stride, i => i == 0 ? (1, 2, 3, 4) : (5, 6, 7, 8));

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void FlattenRejectsAnUnreadableElementWithoutShiftingTheRemainingVectors()
    {
        var actual = Sts2ShaderVectorArray.Flatten(3, 3, i => i == 1 ? null : (1, 2, 3, 0));

        Assert.Null(actual);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void FlattenRejectsNonFiniteComponents(double invalid)
    {
        Assert.Null(Sts2ShaderVectorArray.Flatten(2, 3, i => i == 0 ? (1, 2, 3, 0) : (5, 6, invalid, 0)));
        Assert.Null(Sts2ShaderVectorArray.Flatten(2, 4, i => i == 0 ? (1, 2, 3, 4) : (5, 6, 7, invalid)));
    }

    [Fact]
    public void CrystalSphereShaderGridCarriesInitialRevealDeltaAndFreshKeyframe()
    {
        var initial = new double[11 * 11 * 3];
        var clock = new RuntimeSceneShaderParamSnapshot("time", "number", Number: 7);
        var circleData = new RuntimeSceneShaderParamSnapshot("circleData", "vector4Array", NumberArray: [1, 2, 3, 4]);
        IReadOnlyList<RuntimeSceneShaderParamSnapshot> initialUniforms = [clock, Grid(initial), circleData];
        Assert.Same(initialUniforms, Sts2CrystalSphereShaderGrid.Initialize(initialUniforms));

        var revealed = (double[])initial.Clone();
        revealed[180] = 1;
        revealed[182] = 7;
        var delta = Sts2CrystalSphereShaderGrid.Apply(initialUniforms, revealed);
        Assert.NotSame(initialUniforms, delta);
        Assert.Same(clock, delta[0]);
        Assert.Equal(revealed, delta[1].NumberArray);
        Assert.Same(circleData, delta[2]);
        Assert.All(initialUniforms[1].NumberArray!, value => Assert.Equal(0d, value));
        Assert.Same(delta, Sts2CrystalSphereShaderGrid.Apply(delta, (double[])revealed.Clone()));

        // A dormant watcher reads the then-current material on add. It has no previous delta to apply.
        var reconnect = Sts2CrystalSphereShaderGrid.Initialize([clock, Grid((double[])revealed.Clone()), circleData]);
        Assert.Equal(revealed, reconnect[1].NumberArray);
    }

    [Fact]
    public void CrystalSphereShaderGridClearsARevealWhenTheCurrentValueIsInvalid()
    {
        var covered = Assert.Single(Sts2CrystalSphereShaderGrid.Initialize(null));
        Assert.Equal("vector3Array", covered.Kind);
        Assert.Equal(11 * 11 * 3, covered.NumberArray!.Count);
        Assert.All(covered.NumberArray, value => Assert.Equal(0d, value));

        var revealed = new double[11 * 11 * 3];
        revealed[0] = 1;
        revealed[2] = 7;
        var previous = Sts2CrystalSphereShaderGrid.Initialize([Grid(revealed)]);
        var nonFinite = (double[])revealed.Clone();
        nonFinite[12] = double.NaN;

        foreach (var invalid in new IReadOnlyList<double>?[] { null, [], [1, 0, 7], nonFinite })
        {
            var cleared = Sts2CrystalSphereShaderGrid.Apply(previous, invalid);
            Assert.NotSame(previous, cleared);
            Assert.Equal(covered, Assert.Single(cleared));
            Assert.Same(cleared, Sts2CrystalSphereShaderGrid.Apply(cleared, invalid));
        }

        var wrongKind = covered with { Kind = "vector4Array", NumberArray = revealed };
        Assert.Equal(covered, Assert.Single(Sts2CrystalSphereShaderGrid.Initialize([wrongKind])));
    }

    private static RuntimeSceneShaderParamSnapshot Grid(IReadOnlyList<double> values)
        => new(Sts2CrystalSphereShaderGrid.Name, Sts2CrystalSphereShaderGrid.Kind, NumberArray: values);
}
