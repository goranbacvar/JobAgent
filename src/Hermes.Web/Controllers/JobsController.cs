using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Hermes.Core.Entities;
using Hermes.Infrastructure.Persistence;
using Hermes.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Hermes.Web.Controllers
{
    [ApiController]
    [Route("api/jobs")]
    public class JobsController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly UserAccessService _userAccess;

        public JobsController(AppDbContext db, UserAccessService userAccess)
        {
            _db = db;
            _userAccess = userAccess;
        }

        [HttpGet("{userId:guid}")]
        public async Task<IActionResult> GetByUser(Guid userId)
        {
            var (allowed, _) = await _userAccess.CanAccessUserAsync(userId);
            if (!allowed) return Unauthorized(new { error = "Access denied." });

            var jobs = await _db.Jobs
                .Where(j => j.UserId == userId)
                .OrderByDescending(j => j.FoundAt)
                .ToListAsync();

            return Ok(jobs.Select(j => new JobVm
            {
                Id = j.Id,
                Status = j.Status,
                Title = j.Title,
                Company = j.Company,
                Location = j.Location,
                WorkspaceType = j.WorkspaceType,
                Url = j.Url,
                Notes = j.Notes,
                FoundAt = j.FoundAt
            }));
        }

        [HttpPost]
        public async Task<IActionResult> Create([FromBody] CreateJobRequest request)
        {
            var (allowed, _) = await _userAccess.CanAccessUserAsync(request.UserId);
            if (!allowed) return Unauthorized(new { error = "Access denied." });

            var job = new Job
            {
                UserId = request.UserId,
                Status = request.Status ?? "found",
                Title = request.Title ?? string.Empty,
                Company = request.Company ?? string.Empty,
                Location = request.Location,
                Url = request.Url,
                Notes = request.Notes
            };

            _db.Jobs.Add(job);
            await _db.SaveChangesAsync();

            return Ok(new { ok = true, id = job.Id });
        }

        [HttpPut("{id:guid}")]
        public async Task<IActionResult> Update(Guid id, [FromBody] UpdateJobRequest request)
        {
            var job = await _db.Jobs.FindAsync(id);
            if (job is null) return NotFound();

            var (allowed, _) = await _userAccess.CanAccessUserAsync(job.UserId);
            if (!allowed) return Unauthorized(new { error = "Access denied." });

            if (!string.IsNullOrWhiteSpace(request.Status))
                job.Status = request.Status;
            if (request.Title is not null)
                job.Title = request.Title;
            if (request.Company is not null)
                job.Company = request.Company;
            if (request.Location is not null)
                job.Location = request.Location;
            if (request.Url is not null)
                job.Url = request.Url;
            if (request.WorkspaceType is not null)
                job.WorkspaceType = request.WorkspaceType;
            if (request.Notes is not null)
                job.Notes = request.Notes;

            job.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            return Ok(new { ok = true });
        }

        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> Delete(Guid id)
        {
            var job = await _db.Jobs.FindAsync(id);
            if (job is null) return NotFound();

            var (allowed, _) = await _userAccess.CanAccessUserAsync(job.UserId);
            if (!allowed) return Unauthorized(new { error = "Access denied." });

            _db.Jobs.Remove(job);
            await _db.SaveChangesAsync();

            return Ok(new { ok = true });
        }

        [HttpPost("batch-delete")]
        public async Task<IActionResult> BatchDelete([FromBody] BatchDeleteRequest request)
        {
            if (request.Ids is null || request.Ids.Count == 0)
                return BadRequest(new { error = "No job IDs provided." });

            var jobs = await _db.Jobs
                .Where(j => request.Ids.Contains(j.Id))
                .ToListAsync();

            if (jobs.Count == 0)
                return NotFound(new { error = "No jobs found." });

            // Verify access for all jobs
            foreach (var job in jobs)
            {
                var (allowed, _) = await _userAccess.CanAccessUserAsync(job.UserId);
                if (!allowed)
                    return Unauthorized(new { error = "Access denied." });
            }

            _db.Jobs.RemoveRange(jobs);
            await _db.SaveChangesAsync();

            return Ok(new { ok = true, deleted = jobs.Count });
        }

        [HttpGet("{userId:guid}/kanban")]
        public async Task<IActionResult> GetKanban(Guid userId)
        {
            var (allowed, _) = await _userAccess.CanAccessUserAsync(userId);
            if (!allowed) return Unauthorized(new { error = "Access denied." });

            var jobs = await _db.Jobs
                .Where(j => j.UserId == userId)
                .OrderByDescending(j => j.FoundAt)
                .ToListAsync();

            return Ok(new KanbanVm
            {
                Found = jobs.Where(j => j.Status == "found").Select(Map).ToList(),
                Applied = jobs.Where(j => j.Status == "applied").Select(Map).ToList(),
                Interview = jobs.Where(j => j.Status == "interview").Select(Map).ToList(),
                Offer = jobs.Where(j => j.Status == "offer").Select(Map).ToList()
            });
        }

        private static JobVm Map(Job j) => new()
        {
            Id = j.Id,
            Status = j.Status,
            Title = j.Title,
            Company = j.Company,
            Location = j.Location,
            WorkspaceType = j.WorkspaceType,
            Url = j.Url,
            Notes = j.Notes,
            FoundAt = j.FoundAt
        };
    }

    public class JobVm
    {
        public Guid Id { get; set; }
        public string Status { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Company { get; set; } = string.Empty;
        public string? Location { get; set; }
        public string? WorkspaceType { get; set; }
        public string? Url { get; set; }
        public string? Notes { get; set; }
        public DateTime FoundAt { get; set; }
    }

    public class CreateJobRequest
    {
        public Guid UserId { get; set; }
        public string? Status { get; set; }
        public string? Title { get; set; }
        public string? Company { get; set; }
        public string? Location { get; set; }
        public string? Url { get; set; }
        public string? Notes { get; set; }
    }

    public class UpdateJobRequest
    {
        public string? Status { get; set; }
        public string? Title { get; set; }
        public string? Company { get; set; }
        public string? Location { get; set; }
        public string? Url { get; set; }
        public string? WorkspaceType { get; set; }
        public string? Notes { get; set; }
    }

    public class KanbanVm
    {
        public List<JobVm> Found { get; set; } = new();
        public List<JobVm> Applied { get; set; } = new();
        public List<JobVm> Interview { get; set; } = new();
        public List<JobVm> Offer { get; set; } = new();
    }

    public class BatchDeleteRequest
    {
        public List<Guid> Ids { get; set; } = new();
    }
}
