using Microsoft.Extensions.Logging.Abstractions;

namespace TrafficBrain.AirportData.Tests;

public sealed class TaxiPathfinderTests
{
    [Fact]
    public void FindPath_SimpleLinearGraph_ReturnsCorrectPath()
    {
        // Arrange: A -> B -> C
        var nodes = new Dictionary<string, TaxiNode>
        {
            ["A"] = new TaxiNode { NodeId = "A", Longitude = 0, Latitude = 0, NodeType = "PARKING" },
            ["B"] = new TaxiNode { NodeId = "B", Longitude = 0.001, Latitude = 0, NodeType = "TAXI" },
            ["C"] = new TaxiNode { NodeId = "C", Longitude = 0.002, Latitude = 0, NodeType = "RUNWAY" }
        };

        var edges = new List<TaxiEdge>
        {
            new() { FromNodeId = "A", ToNodeId = "B", Distance = 100, PathType = "TAXI", Width = 25 },
            new() { FromNodeId = "B", ToNodeId = "C", Distance = 100, PathType = "TAXI", Width = 25 }
        };

        var pathfinder = new TaxiPathfinder(NullLogger<TaxiPathfinder>.Instance);

        // Act
        var path = pathfinder.FindPath(nodes, edges, "A", "C");

        // Assert
        Assert.NotNull(path);
        Assert.Equal(3, path.Count);
        Assert.Equal("A", path[0]);
        Assert.Equal("B", path[1]);
        Assert.Equal("C", path[2]);
    }

    [Fact]
    public void FindPath_GraphWithMultiplePaths_FindsValidPath()
    {
        // Arrange: Graph with two paths from A to D
        //   A -> B -> D (200m)
        //   A -> C -> D (150m) <- shorter, but A* may find either depending on heuristic
        var nodes = new Dictionary<string, TaxiNode>
        {
            ["A"] = new TaxiNode { NodeId = "A", Longitude = 0, Latitude = 0, NodeType = "PARKING" },
            ["B"] = new TaxiNode { NodeId = "B", Longitude = 0.001, Latitude = 0, NodeType = "TAXI" },
            ["C"] = new TaxiNode { NodeId = "C", Longitude = 0, Latitude = 0.001, NodeType = "TAXI" },
            ["D"] = new TaxiNode { NodeId = "D", Longitude = 0.002, Latitude = 0.001, NodeType = "RUNWAY" }
        };

        var edges = new List<TaxiEdge>
        {
            new() { FromNodeId = "A", ToNodeId = "B", Distance = 100, PathType = "TAXI", Width = 25 },
            new() { FromNodeId = "B", ToNodeId = "D", Distance = 100, PathType = "TAXI", Width = 25 },
            new() { FromNodeId = "A", ToNodeId = "C", Distance = 75, PathType = "TAXI", Width = 25 },
            new() { FromNodeId = "C", ToNodeId = "D", Distance = 75, PathType = "TAXI", Width = 25 }
        };

        var pathfinder = new TaxiPathfinder(NullLogger<TaxiPathfinder>.Instance);

        // Act
        var path = pathfinder.FindPath(nodes, edges, "A", "D");

        // Assert
        Assert.NotNull(path);
        Assert.Equal(3, path.Count);
        Assert.Equal("A", path[0]);
        // A* may find either B or C depending on tiebreaking, both are valid paths
        Assert.Contains(path[1], new[] { "B", "C" });
        Assert.Equal("D", path[2]);
    }

    [Fact]
    public void FindPath_NoPathExists_ReturnsNull()
    {
        // Arrange: Disconnected graph
        //   A -> B
        //   C -> D (no connection from A/B to C/D)
        var nodes = new Dictionary<string, TaxiNode>
        {
            ["A"] = new TaxiNode { NodeId = "A", Longitude = 0, Latitude = 0, NodeType = "PARKING" },
            ["B"] = new TaxiNode { NodeId = "B", Longitude = 0.001, Latitude = 0, NodeType = "TAXI" },
            ["C"] = new TaxiNode { NodeId = "C", Longitude = 0.002, Latitude = 0, NodeType = "TAXI" },
            ["D"] = new TaxiNode { NodeId = "D", Longitude = 0.003, Latitude = 0, NodeType = "RUNWAY" }
        };

        var edges = new List<TaxiEdge>
        {
            new() { FromNodeId = "A", ToNodeId = "B", Distance = 100, PathType = "TAXI", Width = 25 },
            new() { FromNodeId = "C", ToNodeId = "D", Distance = 100, PathType = "TAXI", Width = 25 }
        };

        var pathfinder = new TaxiPathfinder(NullLogger<TaxiPathfinder>.Instance);

        // Act
        var path = pathfinder.FindPath(nodes, edges, "A", "D");

        // Assert
        Assert.Null(path);
    }

    [Fact]
    public void FindPath_StartEqualsEnd_ReturnsSingleNode()
    {
        // Arrange
        var nodes = new Dictionary<string, TaxiNode>
        {
            ["A"] = new TaxiNode { NodeId = "A", Longitude = 0, Latitude = 0, NodeType = "PARKING" }
        };

        var edges = new List<TaxiEdge>();

        var pathfinder = new TaxiPathfinder(NullLogger<TaxiPathfinder>.Instance);

        // Act
        var path = pathfinder.FindPath(nodes, edges, "A", "A");

        // Assert
        Assert.NotNull(path);
        Assert.Single(path);
        Assert.Equal("A", path[0]);
    }

    [Fact]
    public void FindPath_ComplexGraph_FindsValidPath()
    {
        // Arrange: More realistic taxi graph with multiple intersections
        //   A -> B -> C -> F
        //   |    |    |
        //   v    v    v
        //   D -> E -> G
        // Find path A -> G
        var nodes = new Dictionary<string, TaxiNode>
        {
            ["A"] = new TaxiNode { NodeId = "A", Longitude = 0, Latitude = 0, NodeType = "PARKING" },
            ["B"] = new TaxiNode { NodeId = "B", Longitude = 0.001, Latitude = 0, NodeType = "TAXI" },
            ["C"] = new TaxiNode { NodeId = "C", Longitude = 0.002, Latitude = 0, NodeType = "TAXI" },
            ["D"] = new TaxiNode { NodeId = "D", Longitude = 0, Latitude = 0.001, NodeType = "TAXI" },
            ["E"] = new TaxiNode { NodeId = "E", Longitude = 0.001, Latitude = 0.001, NodeType = "TAXI" },
            ["F"] = new TaxiNode { NodeId = "F", Longitude = 0.003, Latitude = 0, NodeType = "RUNWAY" },
            ["G"] = new TaxiNode { NodeId = "G", Longitude = 0.002, Latitude = 0.001, NodeType = "RUNWAY" }
        };

        var edges = new List<TaxiEdge>
        {
            // Top row
            new() { FromNodeId = "A", ToNodeId = "B", Distance = 100, PathType = "TAXI", Width = 25 },
            new() { FromNodeId = "B", ToNodeId = "C", Distance = 100, PathType = "TAXI", Width = 25 },
            new() { FromNodeId = "C", ToNodeId = "F", Distance = 100, PathType = "TAXI", Width = 25 },
            // Bottom row
            new() { FromNodeId = "D", ToNodeId = "E", Distance = 100, PathType = "TAXI", Width = 25 },
            new() { FromNodeId = "E", ToNodeId = "G", Distance = 100, PathType = "TAXI", Width = 25 },
            // Vertical connections
            new() { FromNodeId = "A", ToNodeId = "D", Distance = 110, PathType = "TAXI", Width = 25 },
            new() { FromNodeId = "B", ToNodeId = "E", Distance = 110, PathType = "TAXI", Width = 25 },
            new() { FromNodeId = "C", ToNodeId = "G", Distance = 110, PathType = "TAXI", Width = 25 }
        };

        var pathfinder = new TaxiPathfinder(NullLogger<TaxiPathfinder>.Instance);

        // Act
        var path = pathfinder.FindPath(nodes, edges, "A", "G");

        // Assert
        Assert.NotNull(path);
        Assert.True(path.Count >= 3); // At least A -> ? -> G
        Assert.Equal("A", path[0]);
        Assert.Equal("G", path[^1]);
        
        // A* finds a valid path (may be A->B->C->G or A->D->E->G, both 310m)
        Assert.InRange(path.Count, 3, 5);
    }
}
