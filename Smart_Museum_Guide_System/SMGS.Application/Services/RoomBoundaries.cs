using SMGS.Application.DTOs.IndoorMap;

namespace SMGS.Application.Services;

public static class RoomBoundaries
{
    private static int Side(ZonePoint a, ZonePoint b, ZonePoint p)
    {
        double cross = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
        return Math.Abs(cross) <= 1e-12 ? 0 : Math.Sign(cross);
    }

    private static bool OnSegment(ZonePoint a, ZonePoint b, ZonePoint p) =>
        Side(a, b, p) == 0 && p.X >= Math.Min(a.X, b.X) - 1e-12 && p.X <= Math.Max(a.X, b.X) + 1e-12 &&
        p.Y >= Math.Min(a.Y, b.Y) - 1e-12 && p.Y <= Math.Max(a.Y, b.Y) + 1e-12;

    private static bool Intersects(ZonePoint a, ZonePoint b, ZonePoint c, ZonePoint d) =>
        Side(a, b, c) * Side(a, b, d) < 0 && Side(c, d, a) * Side(c, d, b) < 0 ||
        OnSegment(a, b, c) || OnSegment(a, b, d) || OnSegment(c, d, a) || OnSegment(c, d, b);

    public static void ExcludeClosedRooms(MapDocument map, List<int> closed)
    {
        map.ClosedGalleryIds = closed;
        if (closed.Count == 0) return;
        var zones = map.RoomZones?.Where(z => closed.Contains(z.GalleryId)).ToList() ?? [];
        var nodes = map.Nodes.ToDictionary(n => n.Id, n => new ZonePoint(n.X, n.Y));
        bool Inside(ZonePoint p) => zones.Any(z => Contains(z, p));
        var blocked = nodes.Where(n => Inside(n.Value)).Select(n => n.Key).ToHashSet();
        foreach (var marker in map.Markers)
        {
            if (!(marker.GalleryId is int g && closed.Contains(g)) && !Inside(new(marker.X, marker.Y))) continue;
            marker.UnderMaintenance = true;
            marker.IsDestination = false;
            if (marker.NodeId is Guid id) blocked.Add(id);
        }
        bool Crosses(ZonePoint a, ZonePoint b)
        {
            foreach (var zone in zones)
                for (var i = 0; i < zone.Points.Count; i++)
                    if (Intersects(a, b, zone.Points[i], zone.Points[(i + 1) % zone.Points.Count])) return true;
            return false;
        }
        map.Edges.RemoveAll(e => blocked.Contains(e.FromNodeId) || blocked.Contains(e.ToNodeId) ||
            nodes.TryGetValue(e.FromNodeId, out var a) && nodes.TryGetValue(e.ToNodeId, out var b) && Crosses(a, b));
    }

    public static void Validate(List<RoomZone> zones)
    {
        var numbers = new HashSet<int>();
        var galleries = new HashSet<int>();
        if (zones.Count > 500) throw new IndoorMapException("Tối đa 500 vùng phòng trên một sơ đồ.");
        foreach (var zone in zones)
        {
            if (zone is null || !galleries.Add(zone.GalleryId) || zone.Points is not { Count: >= 3 and <= 128 } points)
                throw new IndoorMapException("Mỗi phòng cần một đường bao có từ 3 đến 128 góc.");
            if (zone.RoomNumber is int number && (number < 1 || number > 9999 || !numbers.Add(number)))
                throw new IndoorMapException("Số phòng phải từ 1 đến 9999 và không trùng trên cùng sơ đồ.");
            if (points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) || p.X is < 0 or > 1 || p.Y is < 0 or > 1))
                throw new IndoorMapException("Góc phòng phải nằm trên ảnh sơ đồ.");
            for (int i = 0; i < points.Count; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                var c = points[(i + 2) % points.Count];
                if (a == b || OnSegment(a, b, c) || OnSegment(b, c, a))
                    throw new IndoorMapException("Đường bao phòng có cạnh trùng hoặc gấp ngược.");
                for (int j = i + 2; j < points.Count; j++)
                {
                    if (i == 0 && j == points.Count - 1) continue;
                    if (Intersects(a, b, points[j], points[(j + 1) % points.Count]))
                        throw new IndoorMapException("Đường bao phòng tự cắt. Hãy chọn lại các góc theo thứ tự.");
                }
            }
        }
    }

    public static bool Contains(RoomZone zone, ZonePoint p)
    {
        bool inside = false;
        var points = zone.Points;
        for (int i = 0, j = points.Count - 1; i < points.Count; j = i++)
        {
            var a = points[j]; var b = points[i];
            if (OnSegment(a, b, p)) return true;
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }
}
