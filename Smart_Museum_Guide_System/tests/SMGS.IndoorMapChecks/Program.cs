using Microsoft.AspNetCore.Authorization;
using SkiaSharp;
using SMGS.API.Controllers;
using SMGS.Application.DTOs.IndoorMap;
using SMGS.Application.Services;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Services;

if (args.Contains("--inspect")) { await SchemaInspection.Run(); return; }

var a = new MapNode { Id = Guid.NewGuid(), Label = "A", X = 0, Y = 0 };
var b = new MapNode { Id = Guid.NewGuid(), Label = "B", X = 1, Y = 0 };
var c = new MapNode { Id = Guid.NewGuid(), Label = "C", X = 1, Y = 1 };
var stair1 = new MapNode { Id = Guid.NewGuid(), Label = "Thang A", Type = "stair", ConnectorCode = "A", X = 1 };
var stair2 = new MapNode { Id = Guid.NewGuid(), Label = "Thang A", Type = "stair", ConnectorCode = "A" };
var floor1 = new MapDocument { Id = 1, FloorId = 1, Nodes = [a, stair1], Edges = [new() { Id = Guid.NewGuid(), FromNodeId = a.Id, ToNodeId = stair1.Id }] };
var floor2 = new MapDocument { Id = 2, FloorId = 2, Nodes = [stair2, c], Edges = [new() { Id = Guid.NewGuid(), FromNodeId = stair2.Id, ToNodeId = c.Id }] };
var levels = new[] { floor1, floor2 };
var multi = IndoorGraph.RouteAcrossFloors(levels, 1, a.Id, 2, c.Id, false);
Check(multi.Select(s => s.MapId).SequenceEqual(new[] { 1, 2 }) && multi[0].NodeIds.Last() == stair1.Id
    && multi[1].NodeIds.First() == stair2.Id, "route must follow the configured stairs across floors");
Reject(() => IndoorGraph.RouteAcrossFloors(levels, 1, a.Id, 2, c.Id, true), "stairs in accessible route");
stair1.Type = stair2.Type = "elevator";
Check(IndoorGraph.RouteAcrossFloors(levels, 1, a.Id, 2, c.Id, true).Count == 2, "accessible route can use elevator");
stair2.ConnectorCode = null;
Reject(() => IndoorGraph.RouteAcrossFloors(levels, 1, a.Id, 2, c.Id, false), "unpaired connector");
var graph = new MapDraft { Nodes = [a, b, c], Edges = [new() { Id = Guid.NewGuid(), FromNodeId = a.Id, ToNodeId = b.Id, Bidirectional = false }, new() { Id = Guid.NewGuid(), FromNodeId = b.Id, ToNodeId = c.Id, IsAccessible = false }] };
var route = IndoorGraph.Route(graph, 1000, 200, a.Id, c.Id, false);
Check(route.NodeIds.SequenceEqual(new[] { a.Id, b.Id, c.Id }) && route.Cost == 1200, "Dijkstra must use aspect-correct image distances");
Reject(() => IndoorGraph.Route(graph, 1000, 200, c.Id, a.Id, false), "one-way route");
Reject(() => IndoorGraph.Route(graph, 1000, 200, a.Id, c.Id, true), "accessible-only route");
graph.Edges.Add(new() { Id = Guid.NewGuid(), FromNodeId = b.Id, ToNodeId = a.Id });
Reject(() => IndoorGraph.Validate(graph), "overlapping directed edge"); graph.Edges.RemoveAt(2);
a.X = double.NaN; Reject(() => IndoorGraph.Validate(graph), "non-finite coordinate"); a.X = 0;
graph.Markers.Add(new() { Id = Guid.NewGuid(), Label = "QR", Type = "qr" });
Reject(() => IndoorGraph.Validate(graph), "standalone QR without node"); graph.Markers[0].NodeId = a.Id;
Reject(() => IndoorGraph.Validate(graph), "standalone QR even with node");
graph.Markers[0].Type = "artifact"; graph.Markers[0].ArtifactId = 1;
IndoorGraph.Validate(graph, true);
graph.Markers[0].NodeId = null;
Reject(() => IndoorGraph.Validate(graph, true), "artifact needs navigation node even when not marked destination");
graph.Markers[0].NodeId = a.Id;
graph.Nodes.Add(new() { Id = Guid.NewGuid(), Label = "Isolated" });
Check(IndoorGraph.Warnings(graph).Any(w => w.Contains("tách rời")), "disconnected warning");
graph.Markers[0].Type = "artifact"; graph.Markers[0].IsDestination = true;
graph.Markers[0].ArtifactId = null;
Reject(() => IndoorGraph.Validate(graph, true), "unlinked artifact publish");
Reject(() => IndoorImageStore.Decode("<svg/>"u8.ToArray(), ".png"), "fake image");
using (var bitmap = new SKBitmap(20, 10))
using (var image = SKImage.FromBitmap(bitmap))
{
    foreach (var format in new[] { SKEncodedImageFormat.Png, SKEncodedImageFormat.Jpeg })
    {
        using var encoded = image.Encode(format, 90);
        var bytes = encoded.ToArray();
        var ext = format == SKEncodedImageFormat.Png ? ".png" : ".jpg";
        var decoded = IndoorImageStore.Decode(bytes, ext);
        Check(decoded.Width == 20 && decoded.Height == 10, "image dimensions");
        Reject(() => IndoorImageStore.Decode(bytes, ".gif"), "mismatched extension");
        Reject(() => IndoorImageStore.Decode(bytes[..(bytes.Length / 2)], ext), "truncated image");
    }
}
var auth = (AuthorizeAttribute)Attribute.GetCustomAttribute(typeof(IndoorMapsController), typeof(AuthorizeAttribute))!;
Check(auth.Roles!.Contains(RoleNames.MuseumStaff), "staff controller policy");
Check(typeof(IndoorMapsController).GetMethod("Assign")!.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Single().Roles == RoleNames.Admin, "assignment admin policy");
Check(Attribute.IsDefined(typeof(VisitorDirectoryController), typeof(AuthorizeAttribute)), "visitor directory requires authentication");
var destination = new MapMarker { Id = Guid.NewGuid(), ArtifactId = 11, GalleryId = 3, NodeId = a.Id, IsActive = true, IsDestination = true };
var catalogMap = new MapDocument { FloorId = 2, Nodes = [a], Markers = [destination] };
Check(VisitorMapCatalog.HasDestination(catalogMap, 11, 3, 2), "published destination links to its actual artifact room and floor");
Check(!VisitorMapCatalog.HasDestination(catalogMap, 11, 3, 6), "other floor is excluded");
Check(!VisitorMapCatalog.HasDestination(catalogMap, 11, 4, 2), "other room is excluded");
destination.NodeId = Guid.NewGuid();
Check(!VisitorMapCatalog.HasDestination(catalogMap, 11, 3, 2), "dangling destination node is excluded");
destination.NodeId = a.Id;
destination.IsActive = false;
Check(!VisitorMapCatalog.HasDestination(catalogMap, 11, 3, 2), "inactive destination is excluded");
destination.IsActive = true;
catalogMap.Markers.Add(new MapMarker { Id = Guid.NewGuid(), ArtifactId = 11, GalleryId = 3, NodeId = a.Id, IsActive = true, IsDestination = true });
Check(!VisitorMapCatalog.HasDestination(catalogMap, 11, 3, 2), "ambiguous duplicate destinations are excluded");
Console.WriteLine("PASS: visitor catalog links, room/floor isolation, missing nodes, inactive/ambiguous destinations and authentication.");
Console.WriteLine("PASS: graph validation, directed/accessibility routing, aspect ratio, warnings, real image decode and authorization policies.");
if (args.Contains("--assignments")) await AssignmentChecks.RunAsync();
if (args.Contains("--database") || args.Contains("--database-only")) await DatabaseChecks.RunAsync(includeHttp: !args.Contains("--database-only"));

static void Check(bool valid, string message) { if (!valid) throw new Exception(message); }
static void Reject(Action action, string message)
{
    try { action(); } catch (IndoorMapException) { return; }
    throw new Exception("Expected rejection: " + message);
}
