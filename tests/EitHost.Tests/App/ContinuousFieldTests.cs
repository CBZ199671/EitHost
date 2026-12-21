using System.Windows.Media.Imaging;
using EitHost.App.ViewModels;
using EitHost.App.ViewModels.Workspaces;
using EitHost.Core.Application.Realtime;
using EitHost.Core.Reconstruction;

namespace EitHost.Tests.App;

public sealed class ContinuousFieldTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QuadAndTwoTrianglesHaveIdenticalPixelsAcrossLiveAndPlayback(bool nodal)
    {
        var nodes = new double[,] { { -1, -1 }, { 1, -1 }, { 1, 1 }, { -1, 1 } };
        var quad = new int[,] { { 0, 1, 2, 3 } };
        var triangles = new int[,] { { 0, 1, 2 }, { 0, 2, 3 } };
        RealtimeReconstructionResult Frame(int[,] cells, double[] field) =>
            new(1, "", field, nodes, cells, DateTimeOffset.UtcNow, TimeSpan.Zero, OutputPersisted: false)
            {
                MeshIndexMetadata = ReconstructionMeshIndexMetadata.Canonical(nodal ? "node" : "cell",
                    new string('a', 64), new string('b', 64), 12, 1e-12)
            };
        double[] samples = [1.2, 0.3, 1.7, 0.4];
        var q = Frame(quad, nodal ? samples : [1.5]);
        var t = Frame(triangles, nodal ? samples : [1.5, 1.5]);
        var cache = new VisualizationRenderer.RealtimeImageRasterCache();
        int[] Pixels(RealtimeReconstructionResult result, bool replay)
        {
            var image = (BitmapSource)(replay
                ? cache.RenderWithPersistedPresentation(result, "normal", 1, 1, 1, null, 256)
                : cache.Render(result, "normal", 1, null, 256));
            var pixels = new int[image.PixelWidth * image.PixelHeight];
            image.CopyPixels(pixels, image.PixelWidth * 4, 0);
            return pixels;
        }
        foreach (bool replay in new[] { false, true })
        {
            var expected = Pixels(t, replay);
            Assert.Equal(expected, Pixels(q, replay));
            Assert.Equal(expected, Pixels(q, replay));
        }
        Assert.Equal(4, cache.RasterBuildCount);
    }

    [Fact]
    public void SharedEdgesAndProjectionRespectBothWindingsAndArea()
    {
        foreach (var sign in new[] { -1, 1 })
        {
            Assert.True(VisualizationRenderer.CoversPixel(2 * sign, -1e-13 * sign, sign, sign));
            Assert.False(VisualizationRenderer.CoversPixel(2 * sign, -1e-4 * sign, sign, sign));
        }
        var values = VisualizationRenderer.RealtimeImageRasterCache.ProjectCellValuesToNodes(
            [0, 4], new int[,] { { 0, 1, 2 }, { 0, 3, 2 } }, [1, 3], new double[4], new double[4]);
        Assert.Equal(new double[] { 3, 0, 3, 4 }, values);
    }

    [Fact]
    public void LiveAndArchivedModeLabelsRequireRecordedEvidence()
    {
        Assert.Contains("stable", Pseudo3dVisualizationController.DescribeKrigingMode(
            """{"interpolation_mode":"stable","neighborhood_size":3}"""));
        Assert.Contains("archive", Pseudo3dVisualizationController.DescribeKrigingMode(
            """{"paper_convention":true,"neighborhood_size":8}"""));
        foreach (var text in new[] { "{}", "legacy", """{"neighborhood_size":8}""" })
            Assert.Empty(Pseudo3dVisualizationController.DescribeKrigingMode(text));
    }
}
