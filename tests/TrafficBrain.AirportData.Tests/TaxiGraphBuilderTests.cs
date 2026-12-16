using Microsoft.Extensions.Logging.Abstractions;

namespace TrafficBrain.AirportData.Tests;

public sealed class TaxiGraphBuilderTests
{
    [Fact]
    public void BuildGraph_SimpleTaxiPath_CreatesNodesAndEdges()
    {
        // Arrange
        var taxiPaths = new List<TaxiPathEdge>
        {
            new()
            {
                TaxiPathId = 1,
                AirportId = 1,
                Type = "TAXI",
                Surface = "CONCRETE",
                Width = 25,
                StartType = "PARKING",
                StartLongitude = 2.0,
                StartLatitude = 41.0,
                EndType = "TAXI",
                EndLongitude = 2.001,
                EndLatitude = 41.0
            }
        };

        var parkings = new List<Parking>();
        var builder = new TaxiGraphBuilder(NullLogger<TaxiGraphBuilder>.Instance);

        // Act
        var (nodes, edges) = builder.BuildGraph(taxiPaths, parkings);

        // Assert
        Assert.Equal(2, nodes.Count); // Start and end nodes
        Assert.Single(edges); // One directed edge
        Assert.Equal("TAXI", edges[0].PathType);
        Assert.True(edges[0].Distance > 0); // Distance calculated
    }

    [Fact]
    public void BuildGraph_MultiplePathsSharingNode_MergesNodes()
    {
        // Arrange: Two paths sharing a common endpoint
        // Path 1: A -> B
        // Path 2: B -> C
        // Should create 3 nodes (A, B, C) with B merged
        var taxiPaths = new List<TaxiPathEdge>
        {
            new()
            {
                TaxiPathId = 1,
                AirportId = 1,
                Type = "TAXI",
                Width = 25,
                StartType = "PARKING",
                StartLongitude = 2.0,
                StartLatitude = 41.0,
                EndType = "TAXI",
                EndLongitude = 2.001, // Node B
                EndLatitude = 41.0
            },
            new()
            {
                TaxiPathId = 2,
                AirportId = 1,
                Type = "TAXI",
                Width = 25,
                StartType = "TAXI",
                StartLongitude = 2.001, // Node B (should merge with previous end)
                StartLatitude = 41.0,
                EndType = "RUNWAY",
                EndLongitude = 2.002,
                EndLatitude = 41.0
            }
        };

        var parkings = new List<Parking>();
        var builder = new TaxiGraphBuilder(NullLogger<TaxiGraphBuilder>.Instance);

        // Act
        var (nodes, edges) = builder.BuildGraph(taxiPaths, parkings);

        // Assert
        Assert.Equal(3, nodes.Count); // A, B (merged), C
        Assert.Equal(2, edges.Count); // Two edges
    }

    [Fact]
    public void BuildGraph_NodeNearParking_AssociatesParkingId()
    {
        // Arrange
        var taxiPaths = new List<TaxiPathEdge>
        {
            new()
            {
                TaxiPathId = 1,
                AirportId = 1,
                Type = "TAXI",
                Width = 25,
                StartType = "PARKING",
                StartLongitude = 2.0,
                StartLatitude = 41.0,
                EndType = "TAXI",
                EndLongitude = 2.001,
                EndLatitude = 41.0
            }
        };

        var parkings = new List<Parking>
        {
            new()
            {
                ParkingId = 123,
                AirportId = 1,
                Type = "GM",
                Number = 1,
                Heading = 90,
                HasJetway = true,
                Longitude = 2.0, // Same as start node
                Latitude = 41.0
            }
        };

        var builder = new TaxiGraphBuilder(NullLogger<TaxiGraphBuilder>.Instance);

        // Act
        var (nodes, edges) = builder.BuildGraph(taxiPaths, parkings);

        // Assert
        var startNode = nodes.Values.First(n => n.NodeType == "PARKING");
        Assert.NotNull(startNode.ParkingId);
        Assert.Equal(123, startNode.ParkingId);
    }

    [Fact]
    public void BuildGraph_CalculatesDistanceCorrectly()
    {
        // Arrange: Path spanning ~111m (0.001 degrees latitude at equator ~111m)
        var taxiPaths = new List<TaxiPathEdge>
        {
            new()
            {
                TaxiPathId = 1,
                AirportId = 1,
                Type = "TAXI",
                Width = 25,
                StartType = "TAXI",
                StartLongitude = 0.0,
                StartLatitude = 0.0,
                EndType = "TAXI",
                EndLongitude = 0.0,
                EndLatitude = 0.001 // ~111m north
            }
        };

        var parkings = new List<Parking>();
        var builder = new TaxiGraphBuilder(NullLogger<TaxiGraphBuilder>.Instance);

        // Act
        var (nodes, edges) = builder.BuildGraph(taxiPaths, parkings);

        // Assert
        Assert.Single(edges);
        Assert.InRange(edges[0].Distance, 100, 120); // ~111m with tolerance
    }
}
