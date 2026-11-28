using Microsoft.AspNetCore.Authorization;
using AutoMapper;
using CRM.DTOs.Requests;
using CRM.DTOs.Responses;
using CRM.Models;
using CRM.Services.Abstractions;
using Microsoft.AspNetCore.Mvc;

namespace CRM.Controllers;

[Authorize(Roles = "agent,manager,admin")]
[ApiController]
[Route("api/[controller]")]
public class ActivitiesController(IActivityService service, IMapper mapper) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IEnumerable<ActivityResponse>>> GetAll(CancellationToken token) =>
        Ok(mapper.Map<IEnumerable<ActivityResponse>>(await service.GetAllAsync(cancellationToken: token)));

    [HttpGet("follow-up")]
    public async Task<ActionResult<ActivityFollowUpResponse>> FollowUp(CancellationToken token) =>
        Ok(await service.GetFollowUpAsync(token));

    [HttpGet("{id}")]
    public async Task<ActionResult<ActivityResponse>> GetById(int id, CancellationToken token)
    {
        var entity = await service.GetByIdAsync(id, cancellationToken: token);
        return entity is null ? NotFound() : Ok(mapper.Map<ActivityResponse>(entity));
    }

    [HttpPost]
    public async Task<ActionResult<ActivityResponse>> Post(ActivityCreateRequest request, CancellationToken token)
    {
        var created = await service.CreateAsync(mapper.Map<Activity>(request), token);
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, mapper.Map<ActivityResponse>(created));
    }

    [HttpPut("{id}")]
    public async Task<ActionResult<ActivityResponse>> Put(int id, ActivityUpdateRequest request, CancellationToken token)
    {
        var updated = await service.UpdateAsync(id, mapper.Map<Activity>(request), token);
        return updated is null ? NotFound() : Ok(mapper.Map<ActivityResponse>(updated));
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id, CancellationToken token) =>
        await service.DeleteAsync(id, token) ? NoContent() : NotFound();
}
