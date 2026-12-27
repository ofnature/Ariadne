namespace Ariadne.Tests;

public class DtrTextTests
{
    [Fact]
    public void Build_StandsBesideReady_WhileAnOlderMeshServes()
        => Assert.Equal("Ready | Building 45%", DtrProvider.MeshText(true, ZoneMeshStatus.LocalCurrent, 0.456f));

    [Fact]
    public void Build_ReplacesTheStatus_WhenThereIsNoMesh()
    {
        Assert.Equal("Building 0%", DtrProvider.MeshText(true, ZoneMeshStatus.Missing, 0f)); // just started, or waiting its turn
        Assert.Equal("Building 100%", DtrProvider.MeshText(true, ZoneMeshStatus.Missing, 1f));
    }

    [Fact]
    public void NoBuild_ShowsTheStatus()
    {
        Assert.Equal("Ready", DtrProvider.MeshText(true, ZoneMeshStatus.MnemosyneCached, -1f));
        Assert.Equal("No mesh", DtrProvider.MeshText(true, ZoneMeshStatus.Missing, -1f));
        Assert.Equal("…", DtrProvider.MeshText(true, ZoneMeshStatus.NotReady, -1f));
        Assert.Equal("Offline", DtrProvider.MeshText(false, ZoneMeshStatus.NotReady, -1f));
        Assert.Equal("Offline", DtrProvider.MeshText(false, ZoneMeshStatus.MnemosyneUnavailable, -1f));
    }
}
