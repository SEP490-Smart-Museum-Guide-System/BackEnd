using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Common;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Infrastructure.Data;

namespace SMGS.API.Controllers;

[ApiController, Route("api/museums/{museumId:int}/display-translations")]
[Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
public class DisplayTranslationsController(ApplicationDbContext db, IAccountAdminService accounts) : ControllerBase
{
    public record Entry(string Kind, int Id, string? Name, string? NameEn, string? Description = null, string? DescriptionEn = null);
    public record Edit([StringLength(300)] string? NameEn, [StringLength(2000)] string? DescriptionEn, [StringLength(2000)] string? BenefitsVi = null);

    private Task<bool> CanEdit(int museumId) =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var user)
            ? accounts.CanManageMuseumAsync(user, User.IsInRole(RoleNames.Admin), museumId)
            : Task.FromResult(false);

    [HttpGet]
    public async Task<IActionResult> List(int museumId, CancellationToken token)
    {
        if (!await CanEdit(museumId)) return Forbid();
        var buildings = db.Buildings.Where(b => b.MuseumId == museumId);
        var floors = db.Floors.Where(f => buildings.Any(b => b.Id == f.BuildingId));
        var rows = await buildings.Select(b => new Entry("building", b.Id, b.Name, b.NameEn, null, null)).ToListAsync(token);
        rows.AddRange(await floors.Select(f => new Entry("floor", f.Id, f.Name, f.NameEn, null, null)).ToListAsync(token));
        rows.AddRange(await db.Galleries.Where(g => floors.Any(f => f.Id == g.FloorId)).Select(g =>
            new Entry("gallery", g.Id, g.Name, g.NameEn, g.Description, g.DescriptionEn)).ToListAsync(token));
        rows.AddRange(await db.Topics.Where(t => t.MuseumId == museumId).Select(t =>
            new Entry("topic", t.Id, t.Name, t.NameEn, t.Description, t.DescriptionEn)).ToListAsync(token));
        rows.AddRange(await db.CommerceProducts.Where(p => p.MuseumId == museumId).Select(p =>
            new Entry(p.Kind, p.Id, p.Name, p.NameEn, p.BenefitsVi, p.BenefitsEn)).ToListAsync(token));
        return Ok(ResponseDto<List<Entry>>.Success(rows));
    }

    [HttpPut("{kind}/{id:int}")]
    public async Task<IActionResult> Save(int museumId, string kind, int id, Edit edit, CancellationToken token)
    {
        if (!await CanEdit(museumId)) return Forbid();
        var name = string.IsNullOrWhiteSpace(edit.NameEn) ? null : edit.NameEn.Trim();
        var description = string.IsNullOrWhiteSpace(edit.DescriptionEn) ? null : edit.DescriptionEn.Trim();
        var buildings = db.Buildings.Where(b => b.MuseumId == museumId);
        var floors = db.Floors.Where(f => buildings.Any(b => b.Id == f.BuildingId));
        var changed = kind switch
        {
            "building" => await buildings.Where(b => b.Id == id).ExecuteUpdateAsync(s => s.SetProperty(b => b.NameEn, name), token),
            "floor" => await floors.Where(f => f.Id == id).ExecuteUpdateAsync(s => s.SetProperty(f => f.NameEn, name), token),
            "gallery" => await db.Galleries.Where(g => g.Id == id && floors.Any(f => f.Id == g.FloorId))
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.NameEn, name).SetProperty(g => g.DescriptionEn, description), token),
            "topic" => await db.Topics.Where(t => t.Id == id && t.MuseumId == museumId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.NameEn, name).SetProperty(t => t.DescriptionEn, description), token),
            "digital" => await db.CommerceProducts.Where(p => p.Id == id && p.MuseumId == museumId && p.Kind == kind)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.NameEn, name).SetProperty(p => p.BenefitsEn, description)
                    .SetProperty(p => p.BenefitsVi, p => edit.BenefitsVi == null ? p.BenefitsVi : edit.BenefitsVi.Trim()), token),
            "admission" => await db.CommerceProducts.Where(p => p.Id == id && p.MuseumId == museumId && p.Kind == kind)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.NameEn, name), token),
            _ => 0
        };
        return changed == 0 ? NotFound() : Ok(ResponseDto<bool>.Success(true));
    }
}
