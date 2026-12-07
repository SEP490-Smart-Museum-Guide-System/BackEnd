using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SMGS.API.Controllers;
using SMGS.Application.DTOs.IndoorMap;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Services;

internal static class VisitorEnglishChecks
{
    public static async Task Run(ApplicationDbContext db, int museum, int otherMuseum, Guid staff, Artifact artifact, Topic topic)
    {
        var edit = new DisplayTranslationsController(db, new AccountAdminService(null!, db))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, staff.ToString())], "test"))
            } }
        };
        var building = new Building { MuseumId = museum, Name = "Tòa chính" };
        var ticket = new CommerceProduct { MuseumId = museum, Kind = "admission", Name = "Vé", IsActive = true };
        var pass = new CommerceProduct { MuseumId = museum, Kind = "digital", Name = "Gói", IsActive = true };
        db.AddRange(building, ticket, pass, new ArtifactTranslation { ArtifactId = artifact.Id, LanguageCode = "en", Name = "Ceramic jar" });
        await db.SaveChangesAsync();
        var floor = new Floor { BuildingId = building.Id, LevelNo = 0, Name = "Tầng trệt" };
        db.Add(floor); await db.SaveChangesAsync();
        var room = new Gallery { FloorId = floor.Id, Name = "Phòng gốm" };
        var map = new IndoorMap { MuseumId = museum, FloorId = floor.Id, Name = "Sơ đồ" };
        db.AddRange(room, map); await db.SaveChangesAsync();

        foreach (var (kind, id, name) in new[] {
            ("building", building.Id, "Main building"), ("floor", floor.Id, "Ground floor"),
            ("gallery", room.Id, "Ceramics gallery"), ("topic", topic.Id, "Ceramics"),
            ("admission", ticket.Id, "Admission"), ("digital", pass.Id, "Digital pass")
        })
        {
            if (await edit.Save(museum, kind, id, new(name, null), default) is not OkObjectResult)
                throw new Exception("Translation save failed: " + kind);
        }
        if (await edit.Save(otherMuseum, "topic", topic.Id, new("Wrong museum", null), default) is not ForbidResult)
            throw new Exception("Translation write escaped museum assignment");
        var listed = (OkObjectResult)await edit.List(museum, default);
        if (!JsonSerializer.Serialize(listed.Value).Contains("Digital pass")) throw new Exception("Editor could not reload its translation");

        var snapshot = new MapDocument { Id = map.Id, MuseumId = museum, FloorId = floor.Id, Name = map.Name, NameEn = "Floor plan",
            Markers = [new() { Type = "artifact", Label = artifact.Name, ArtifactId = artifact.Id }, new() { Label = "Cửa", LabelEn = "Door" }] };
        map.PublishedJson = JsonSerializer.Serialize(snapshot);
        await db.SaveChangesAsync();
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new("en");
            var publicMap = await new IndoorMapService(db).Published(map.Id);
            if (publicMap.Name != "Floor plan" || publicMap.Markers[0].Label != "Ceramic jar" || publicMap.Markers[1].Label != "Door")
                throw new Exception("Published map translations failed");
            var directory = (OkObjectResult)await new VisitorDirectoryController(db).Get(museum, default);
            var json = JsonSerializer.Serialize(directory.Value);
            foreach (var text in new[] { "Main building", "Ground floor", "Ceramics gallery" })
                if (!json.Contains(text)) throw new Exception("Directory missing " + text);
            var commerce = new CommerceService(db);
            if (!(await commerce.Products(museum, false, null, false)).Any(p => p.Name == "Digital pass") ||
                !(await commerce.AdmissionOffers(museum, null, false)).Any(p => p.Name == "Admission"))
                throw new Exception("Visitor commerce names were not translated");
            var topics = await new TopicService(db).GetAllAsync(museum, null, true, 1, 50);
            if (!topics.Data!.Items.Any(t => t.Name == "Ceramics")) throw new Exception("Missing English topic");
            CultureInfo.CurrentUICulture = new("vi");
            if ((await new IndoorMapService(db).Published(map.Id)).Markers[0].Label != artifact.Name ||
                !(await commerce.AdmissionOffers(museum, null, false)).Any(p => p.Name == ticket.Name))
                throw new Exception("English read changed the Vietnamese originals");
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }
}
