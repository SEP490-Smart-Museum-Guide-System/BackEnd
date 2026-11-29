using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SMGS.Application.DTOs.Commerce;
using SMGS.Application.DTOs.Common;
using SMGS.Domain.Constants;
using SMGS.Infrastructure.Services;

namespace SMGS.API.Controllers;

[Route("api/vouchers"), Authorize, TypeFilter(typeof(CommerceExceptionFilter))]
public class VouchersController(VoucherService vouchers) : ExperienceControllerBase
{
    [HttpGet, Authorize(Roles = RoleNames.Visitor)]
    public async Task<IActionResult> Offers() => Ok(ResponseDto<object>.Success(await vouchers.List(false)));

    [HttpGet("me"), Authorize(Roles = RoleNames.Visitor)]
    public async Task<IActionResult> Mine() => Ok(ResponseDto<object>.Success(await vouchers.Mine(UserId)));

    [HttpPost("{id:int}/redeem"), Authorize(Roles = RoleNames.Visitor)]
    public async Task<IActionResult> Redeem(int id, RedeemVoucherRequest request) =>
        Ok(ResponseDto<object>.Success(await vouchers.Redeem(id, request.RequestId, UserId)));

    [HttpGet("manage"), Authorize(Roles = RoleNames.Admin)]
    public async Task<IActionResult> Manage() => Ok(ResponseDto<object>.Success(await vouchers.List(true)));

    [HttpPost("manage"), Authorize(Roles = RoleNames.Admin)]
    public async Task<IActionResult> Create(VoucherOfferRequest request) =>
        Ok(ResponseDto<object>.Success(await vouchers.Save(null, request)));

    [HttpPut("manage/{id:int}"), Authorize(Roles = RoleNames.Admin)]
    public async Task<IActionResult> Update(int id, VoucherOfferRequest request) =>
        Ok(ResponseDto<object>.Success(await vouchers.Save(id, request)));
}
