using Microsoft.Extensions.Logging.Abstractions;

namespace TrafficBrain.ModelCatalog.Tests;

public sealed class ModelCatalogTests
{
    private static ModelCatalog CreateTestCatalog(List<AircraftModel> models)
    {
        var options = new ModelCatalogOptions
        {
            CommunityFolderPath = "C:\\Fake\\Community",
            EnableFsltl = false,
            EnableAig = false,
            CacheFilePath = null,
            GenericFallbackTitle = "Generic_Airliner"
        };

        var catalog = new ModelCatalog(options, NullLogger<ModelCatalog>.Instance);

        // Inject models directly for testing (using reflection to access private fields)
        var allModelsField = typeof(ModelCatalog).GetField("_allModels", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var indexField = typeof(ModelCatalog).GetField("_index", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var buildIndexMethod = typeof(ModelCatalog).GetMethod("BuildIndex", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        allModelsField!.SetValue(catalog, models);
        buildIndexMethod!.Invoke(catalog, null);

        return catalog;
    }

    [Fact]
    public void ExactMatch_ReturnsCorrectTitle()
    {
        // Arrange
        var models = new List<AircraftModel>
        {
            new() { Title = "FSLTL_A20N_BAW", IcaoType = "A20N", IcaoAirline = "BAW", Source = "FSLTL", AircraftCfgPath = "" },
            new() { Title = "FSLTL_A20N_AFL", IcaoType = "A20N", IcaoAirline = "AFL", Source = "FSLTL", AircraftCfgPath = "" },
        };
        var catalog = CreateTestCatalog(models);

        // Act
        var result = catalog.GetBestMatch("A20N", "BAW");

        // Assert
        Assert.Equal("FSLTL_A20N_BAW", result);
    }

    [Fact]
    public void SameType_DifferentAirline_PrefersGeneric()
    {
        // Arrange
        var models = new List<AircraftModel>
        {
            new() { Title = "FSLTL_A20N_ZZZZ", IcaoType = "A20N", IcaoAirline = "ZZZZ", Source = "FSLTL", AircraftCfgPath = "" },
            new() { Title = "FSLTL_A20N_AFL", IcaoType = "A20N", IcaoAirline = "AFL", Source = "FSLTL", AircraftCfgPath = "" },
        };
        var catalog = CreateTestCatalog(models);

        // Act - requested airline BAW doesn't exist, should prefer generic ZZZZ
        var result = catalog.GetBestMatch("A20N", "BAW");

        // Assert
        Assert.Equal("FSLTL_A20N_ZZZZ", result);
    }

    [Fact]
    public void SameType_NoGeneric_UsesAnyAirline()
    {
        // Arrange
        var models = new List<AircraftModel>
        {
            new() { Title = "FSLTL_A20N_AFL", IcaoType = "A20N", IcaoAirline = "AFL", Source = "FSLTL", AircraftCfgPath = "" },
        };
        var catalog = CreateTestCatalog(models);

        // Act
        var result = catalog.GetBestMatch("A20N", "BAW");

        // Assert
        Assert.Equal("FSLTL_A20N_AFL", result);
    }

    [Fact]
    public void EquivalentType_FallsBackCorrectly()
    {
        // Arrange
        var models = new List<AircraftModel>
        {
            new() { Title = "FSLTL_A320_BAW", IcaoType = "A320", IcaoAirline = "BAW", Source = "FSLTL", AircraftCfgPath = "" },
        };
        var catalog = CreateTestCatalog(models);

        // Act - requested A20N (not available), should fallback to A320 (equivalent)
        var result = catalog.GetBestMatch("A20N", "BAW");

        // Assert
        Assert.Equal("FSLTL_A320_BAW", result);
    }

    [Fact]
    public void NoMatch_ReturnsGenericFallback()
    {
        // Arrange
        var models = new List<AircraftModel>
        {
            new() { Title = "FSLTL_B738_BAW", IcaoType = "B738", IcaoAirline = "BAW", Source = "FSLTL", AircraftCfgPath = "" },
        };
        var catalog = CreateTestCatalog(models);

        // Act - requested A20N (not available, no equivalents)
        var result = catalog.GetBestMatch("A20N", "AFL");

        // Assert
        Assert.Equal("Generic_Airliner", result);
    }

    [Fact]
    public void UsedTitles_AvoidsRepetition()
    {
        // Arrange
        var models = new List<AircraftModel>
        {
            new() { Title = "FSLTL_A20N_BAW_1", IcaoType = "A20N", IcaoAirline = "BAW", Source = "FSLTL", AircraftCfgPath = "" },
            new() { Title = "FSLTL_A20N_BAW_2", IcaoType = "A20N", IcaoAirline = "BAW", Source = "FSLTL", AircraftCfgPath = "" },
        };
        var catalog = CreateTestCatalog(models);
        var usedTitles = new HashSet<string> { "FSLTL_A20N_BAW_1" };

        // Act
        var result = catalog.GetBestMatch("A20N", "BAW", usedTitles);

        // Assert
        Assert.Equal("FSLTL_A20N_BAW_2", result);
    }

    [Fact]
    public void GetModelsForType_ReturnsAllMatchingModels()
    {
        // Arrange
        var models = new List<AircraftModel>
        {
            new() { Title = "FSLTL_A20N_BAW", IcaoType = "A20N", IcaoAirline = "BAW", Source = "FSLTL", AircraftCfgPath = "" },
            new() { Title = "FSLTL_A20N_AFL", IcaoType = "A20N", IcaoAirline = "AFL", Source = "FSLTL", AircraftCfgPath = "" },
            new() { Title = "FSLTL_B738_BAW", IcaoType = "B738", IcaoAirline = "BAW", Source = "FSLTL", AircraftCfgPath = "" },
        };
        var catalog = CreateTestCatalog(models);

        // Act
        var result = catalog.GetModelsForType("A20N");

        // Assert
        Assert.Equal(2, result.Count);
        Assert.All(result, m => Assert.Equal("A20N", m.IcaoType));
    }

    [Fact]
    public void GetStats_ReturnsCorrectCounts()
    {
        // Arrange
        var models = new List<AircraftModel>
        {
            new() { Title = "FSLTL_A20N_BAW", IcaoType = "A20N", IcaoAirline = "BAW", Source = "FSLTL", AircraftCfgPath = "" },
            new() { Title = "FSLTL_A20N_AFL", IcaoType = "A20N", IcaoAirline = "AFL", Source = "FSLTL", AircraftCfgPath = "" },
            new() { Title = "AIG_B738_BAW", IcaoType = "B738", IcaoAirline = "BAW", Source = "AIG", AircraftCfgPath = "" },
        };
        var catalog = CreateTestCatalog(models);

        // Act
        var stats = catalog.GetStats();

        // Assert
        Assert.Equal(3, stats.TotalModels);
        Assert.Equal(2, stats.FsltlModels);
        Assert.Equal(1, stats.AigModels);
        Assert.Equal(2, stats.AircraftTypes); // A20N, B738
        Assert.Equal(2, stats.Airlines); // BAW, AFL
    }
}
