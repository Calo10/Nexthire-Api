using nexthire_api.Billing;
using nexthire_api.DTOs;
using nexthire_api.Repositories;

namespace nexthire_api.Services;

public class JobService : IJobService
{
    private readonly IJobRepository _repo;
    private readonly IBillingGuard _billing;

    public JobService(IJobRepository repo, IBillingGuard billing)
    {
        _repo = repo;
        _billing = billing;
    }

    public async Task<IEnumerable<JobDto>> GetAllJobsAsync(Guid orgId)
    {
        return await _repo.GetAllAsync(orgId);
    }

    public async Task<JobDto?> GetJobByIdAsync(Guid orgId, Guid id)
    {
        return await _repo.GetByIdAsync(orgId, id);
    }

    public async Task<IEnumerable<JobDto>> GetPublicOpenJobsAsync(Guid orgId)
    {
        return await _repo.GetPublicOpenAsync(orgId);
    }

    public async Task<JobDto?> GetPublicOpenJobByIdAsync(Guid orgId, Guid id)
    {
        return await _repo.GetPublicOpenByIdAsync(orgId, id);
    }

    public async Task<JobDto> CreateJobAsync(Guid orgId, Guid createdByUserId, CreateJobDto createJobDto)
    {
        ValidateLanguage(createJobDto.Language);
        // Status defaults to Open in the repository, so a job without status consumes an active-job slot; drafts do not.
        var requested = NextHireBillingFeatures.IsActiveJobStatus(createJobDto.Status ?? "Open") ? 1 : 0;
        return await _billing.WithCapacityAsync(orgId, NextHireBillingFeatures.ActiveJobs, requested,
            _ => _repo.CreateAsync(orgId, createdByUserId, createJobDto));
    }

    public async Task<JobDto?> UpdateJobAsync(Guid orgId, Guid id, UpdateJobDto updateJobDto)
    {
        ValidateLanguage(updateJobDto.Language);
        if (updateJobDto.Status is null)
            return await _repo.UpdateAsync(orgId, id, updateJobDto);

        // Publish / reopen / reactivate: only an inactive → active transition consumes a slot; closing releases it.
        var existing = await _repo.GetByIdAsync(orgId, id);
        if (existing is null)
            return null;
        var requested = !NextHireBillingFeatures.IsActiveJobStatus(existing.Status) && NextHireBillingFeatures.IsActiveJobStatus(updateJobDto.Status) ? 1 : 0;
        return await _billing.WithCapacityAsync(orgId, NextHireBillingFeatures.ActiveJobs, requested,
            _ => _repo.UpdateAsync(orgId, id, updateJobDto));
    }

    public async Task<JobDto?> TouchUpdatedAtAsync(Guid orgId, Guid id)
    {
        return await _repo.TouchUpdatedAtAsync(orgId, id);
    }

    public Task<JobAdDesignDto?> GetAdDesignAsync(Guid orgId, Guid jobId, CancellationToken cancellationToken = default)
        => _repo.GetAdDesignAsync(orgId, jobId, cancellationToken);

    public async Task<JobAdDesignDto?> SaveAdDesignAsync(
        Guid orgId,
        Guid jobId,
        SaveJobAdDesignRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var raw = (request.ImageBase64 ?? string.Empty).Trim();
        if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = raw.IndexOf(',');
            if (comma >= 0)
                raw = raw[(comma + 1)..];
        }

        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("ImageBase64 is required.");

        try
        {
            _ = Convert.FromBase64String(raw);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException("ImageBase64 is invalid.", ex);
        }

        request.ImageBase64 = raw;
        if (string.IsNullOrWhiteSpace(request.ImageContentType))
            request.ImageContentType = "image/png";

        return await _repo.SaveAdDesignAsync(orgId, jobId, request, cancellationToken);
    }

    public Task<bool> DeleteAdDesignAsync(Guid orgId, Guid jobId, CancellationToken cancellationToken = default)
        => _repo.DeleteAdDesignAsync(orgId, jobId, cancellationToken);

    public async Task<(bool Deleted, bool NotFound, bool HasApplications)> DeleteJobAsync(Guid orgId, Guid id)
    {
        var existing = await _repo.GetByIdAsync(orgId, id);
        if (existing == null)
            return (false, true, false);

        if (await _repo.HasApplicationsAsync(orgId, id))
            return (false, false, true);

        var deleted = await _repo.DeleteAsync(orgId, id);
        if (deleted && NextHireBillingFeatures.IsActiveJobStatus(existing.Status))
            await _billing.ReportCapacityAsync(orgId, NextHireBillingFeatures.ActiveJobs);
        return (deleted, !deleted, false);
    }

    private static void ValidateLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return;

        if (!JobLanguageCodes.Allowed.Contains(language.Trim()))
            throw new ArgumentException("language must be 'es' or 'en'.");
    }
}

