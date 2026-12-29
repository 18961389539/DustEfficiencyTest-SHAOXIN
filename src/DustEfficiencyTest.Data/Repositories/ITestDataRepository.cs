using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Data.Repositories;

public interface ITestDataRepository
{
    Task EnsureInitializedAsync(CancellationToken cancellationToken = default);
    Task<AcquisitionSettings> GetOrCreateSettingsAsync(CancellationToken cancellationToken = default);
    Task SaveSettingsAsync(AcquisitionSettings settings, CancellationToken cancellationToken = default);
    Task<TestSessionSummary> CreateSessionAsync(
        DateTime startTime,
        AcquisitionSettings settings,
        int targetCycleCount = 1,
        float dustWeight = 0,
        float binEmptyWeight = 0,
        float binAfterWeight = 0,
        ProgramInfoPositions? programInfo = null,
        CancellationToken cancellationToken = default);
    Task UpdateSessionWeightsAsync(
        int sessionId,
        float dustWeight,
        float binEmptyWeight,
        float binAfterWeight,
        CancellationToken cancellationToken = default);
    Task CompleteSessionAsync(
        int sessionId,
        DateTime endTime,
        int sampleCount,
        int completedCycleCount = 1,
        int targetCycleCount = 1,
        CancellationToken cancellationToken = default);
    Task ReopenSessionAsync(
        int sessionId,
        int targetCycleCount,
        CancellationToken cancellationToken = default);
    Task AddMeasurementBatchAsync(int sessionId, IReadOnlyList<MeasurementSample> samples, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TestSessionSummary>> GetRecentSessionsAsync(int maxCount = 50, CancellationToken cancellationToken = default);
    Task<(TestSessionSummary? Session, IReadOnlyList<MeasurementSample> Samples)> GetSessionSamplesAsync(int sessionId, CancellationToken cancellationToken = default);
    Task DeleteSessionAsync(int sessionId, CancellationToken cancellationToken = default);
    Task AddReportExportAsync(ReportExportRecord record, CancellationToken cancellationToken = default);
}
