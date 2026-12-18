using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using BlazorDataOrchestrator.Core.Configuration;
using BlazorDataOrchestrator.Core.Data;
using BlazorDataOrchestrator.Core.Models;
using BlazorDataOrchestrator.Core.Services;
using CSScriptLib;
using Microsoft.EntityFrameworkCore;

namespace BlazorDataOrchestrator.Core
{
    /// <summary>
    /// Represents a log entry from Azure Table Storage.
    /// </summary>
    public class JobLogEntry
    {
        public string PartitionKey { get; set; } = "";
        public string RowKey { get; set; } = "";
        public string Action { get; set; } = "";
        public string Details { get; set; } = "";
        public string Level { get; set; } = "Info";
        public DateTime Timestamp { get; set; }
        public int JobId { get; set; }
        public int JobInstanceId { get; set; }
    }

    public sealed record JobLogQueryResult(List<JobLogEntry> Entries, IReadOnlyList<int> FailedJobIds);

    internal sealed class NewestLogCollector
    {
        private readonly int _capacity;
        private readonly object _sync = new();
        private readonly PriorityQueue<JobLogEntry, DateTime> _entries = new();

        public NewestLogCollector(int capacity)
        {
            _capacity = Math.Max(0, capacity);
        }

        public void Add(JobLogEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);

            lock (_sync)
            {
                if (_capacity == 0)
                {
                    return;
                }

                if (_entries.Count < _capacity)
                {
                    _entries.Enqueue(entry, entry.Timestamp);
                    return;
                }

                if (_entries.TryPeek(out _, out var oldestTimestamp) &&
                    entry.Timestamp > oldestTimestamp)
                {
                    _entries.Dequeue();
                    _entries.Enqueue(entry, entry.Timestamp);
                }
            }
        }

        public List<JobLogEntry> ToNewestFirstList()
        {
            lock (_sync)
            {
                return _entries.UnorderedItems
                    .Select(item => item.Element)
                    .OrderByDescending(entry => entry.Timestamp)
                    .ToList();
            }
        }
    }

    public class JobManager
    {
        private readonly string _sqlConnectionString;
        private readonly string _blobConnectionString;
        private readonly string _queueConnectionString;
        private readonly string _tableConnectionString;
        private readonly ReservedConnectionStrings _reserved;
        private readonly TableClient _logTableClient;
        private readonly QueueClient _jobQueueClient;
        private readonly BlobContainerClient _packageContainerClient;
        private readonly TableServiceClient? _tableServiceClient;
        private readonly QueueServiceClient? _queueServiceClient;
        private readonly BlobServiceClient? _blobServiceClient;
        private readonly Func<string?, int?, CancellationToken, IAsyncEnumerable<TableEntity>> _queryLogEntries;
        private readonly JobPackageVersionStore? _packageVersionStore;
        private readonly PackageWriteCoordinator? _packageWriteCoordinator;

        public bool KeepPackageHistory { get; set; } = true;
        public int MaxPackageVersionsPerJob { get; set; } = 20;

        /// <summary>
        /// Creates a JobManager using raw connection strings. Suitable for local dev with Azurite
        /// or when using traditional storage account connection strings with account keys.
        /// </summary>
        public JobManager(string sqlConnectionString, string blobConnectionString, string queueConnectionString, string tableConnectionString)
        {
            _sqlConnectionString = sqlConnectionString;
            _blobConnectionString = blobConnectionString;
            _queueConnectionString = queueConnectionString;
            _tableConnectionString = tableConnectionString;
            _reserved = new ReservedConnectionStrings(blobConnectionString, queueConnectionString, tableConnectionString, sqlConnectionString);

            // Initialize clients from connection strings
            var tableServiceClient = new TableServiceClient(_tableConnectionString);
            _tableServiceClient = tableServiceClient;
            _logTableClient = tableServiceClient.GetTableClient("JobLogs");
            _logTableClient.CreateIfNotExists();

            var queueServiceClient = new QueueServiceClient(_queueConnectionString);
            _queueServiceClient = queueServiceClient;
            _jobQueueClient = queueServiceClient.GetQueueClient("default");
            _jobQueueClient.CreateIfNotExists();

            var blobServiceClient = new BlobServiceClient(_blobConnectionString);
            _blobServiceClient = blobServiceClient;
            _packageContainerClient = blobServiceClient.GetBlobContainerClient("jobs");
            _packageContainerClient.CreateIfNotExists();

            _queryLogEntries = (filter, maxPerPage, cancellationToken) =>
                _logTableClient.QueryAsync<TableEntity>(
                    filter: filter,
                    maxPerPage: maxPerPage,
                    cancellationToken: cancellationToken);
            _packageVersionStore = new JobPackageVersionStore(tableServiceClient, _packageContainerClient);
            _packageWriteCoordinator = CreatePackageWriteCoordinator();
        }

        /// <summary>
        /// Creates a JobManager using pre-configured Azure SDK clients from DI.
        /// Suitable for Azure deployment where Aspire injects managed-identity-backed clients.
        /// </summary>
        public JobManager(string sqlConnectionString, BlobServiceClient blobServiceClient, QueueServiceClient queueServiceClient, TableServiceClient tableServiceClient, ReservedConnectionStrings? reserved = null)
        {
            _sqlConnectionString = sqlConnectionString;
            _reserved = reserved ?? new ReservedConnectionStrings(
                Blobs: string.Empty,
                Queues: string.Empty,
                Tables: string.Empty,
                BlazorOrchestratorDb: sqlConnectionString);
            _blobConnectionString = _reserved.Blobs;
            _queueConnectionString = _reserved.Queues;
            _tableConnectionString = _reserved.Tables;

            _tableServiceClient = tableServiceClient;
            _logTableClient = tableServiceClient.GetTableClient("JobLogs");
            _logTableClient.CreateIfNotExists();

            _queueServiceClient = queueServiceClient;
            _jobQueueClient = queueServiceClient.GetQueueClient("default");
            _jobQueueClient.CreateIfNotExists();

            _blobServiceClient = blobServiceClient;
            _packageContainerClient = blobServiceClient.GetBlobContainerClient("jobs");
            _packageContainerClient.CreateIfNotExists();

            _queryLogEntries = (filter, maxPerPage, cancellationToken) =>
                _logTableClient.QueryAsync<TableEntity>(
                    filter: filter,
                    maxPerPage: maxPerPage,
                    cancellationToken: cancellationToken);
            _packageVersionStore = new JobPackageVersionStore(tableServiceClient, _packageContainerClient);
            _packageWriteCoordinator = CreatePackageWriteCoordinator();
        }

        internal JobManager(
            Func<string?, int?, CancellationToken, IAsyncEnumerable<TableEntity>> queryLogEntries)
        {
            ArgumentNullException.ThrowIfNull(queryLogEntries);

            _sqlConnectionString = string.Empty;
            _blobConnectionString = string.Empty;
            _queueConnectionString = string.Empty;
            _tableConnectionString = string.Empty;
            _reserved = new ReservedConnectionStrings(string.Empty, string.Empty, string.Empty, string.Empty);
            _logTableClient = null!;
            _jobQueueClient = null!;
            _packageContainerClient = null!;
            _queryLogEntries = queryLogEntries;
        }

        private PackageWriteCoordinator CreatePackageWriteCoordinator() =>
            new(
                async (blobName, content, ct) =>
                {
                    if (content.CanSeek)
                    {
                        content.Position = 0;
                    }

                    var blob = _packageContainerClient.GetBlobClient(blobName);
                    await blob.UploadAsync(
                        content,
                        new Azure.Storage.Blobs.Models.BlobHttpHeaders
                        {
                            ContentType = "application/octet-stream"
                        },
                        cancellationToken: ct);
                },
                SaveJobCodeFileAsync,
                ReadJobCodeFileFreshAsync,
                async (blobName, ct) =>
                {
                    try
                    {
                        var properties = await _packageContainerClient
                            .GetBlobClient(blobName)
                            .GetPropertiesAsync(cancellationToken: ct);
                        return properties.Value.LastModified;
                    }
                    catch (Azure.RequestFailedException ex) when (ex.Status == 404)
                    {
                        return null;
                    }
                },
                async (blobName, ct) =>
                    await _packageContainerClient
                        .GetBlobClient(blobName)
                        .DeleteIfExistsAsync(cancellationToken: ct),
                _packageVersionStore,
                (level, message) => LogAsync(
                    "PackageVersion",
                    message,
                    level));

        private async Task SaveJobCodeFileAsync(
            int jobId,
            string blobName,
            CancellationToken cancellationToken)
        {
            using var context = CreateDbContext();
            var job = await context.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);
            if (job is null)
            {
                throw new ArgumentException($"Job {jobId} not found.");
            }

            job.JobCodeFile = blobName;
            job.UpdatedDate = DateTime.UtcNow;
            job.UpdatedBy = "System";
            await context.SaveChangesAsync(cancellationToken);
        }

        private async Task<string?> ReadJobCodeFileFreshAsync(
            int jobId,
            CancellationToken cancellationToken)
        {
            using var context = CreateDbContext();
            return await context.Jobs
                .AsNoTracking()
                .Where(job => job.Id == jobId)
                .Select(job => job.JobCodeFile)
                .FirstOrDefaultAsync(cancellationToken);
        }

        private ApplicationDbContext CreateDbContext()
        {
            var optionsBuilder = new DbContextOptionsBuilder<ApplicationDbContext>();
            optionsBuilder.UseSqlServer(_sqlConnectionString);
            var context = new ApplicationDbContext(optionsBuilder.Options);
            return context;
        }

        private async Task LogAsync(string action, string details, string level = "Info", int? jobId = null, int? jobInstanceId = null)
        {
            try
            {
                // Partition key format: {JobId}-{JobInstanceId} if available, otherwise fallback to date-based partitioning
                string partitionKey = jobId.HasValue && jobInstanceId.HasValue
                    ? $"{jobId.Value}-{jobInstanceId.Value}"
                    : jobId.HasValue
                        ? $"{jobId.Value}-0"
                        : DateTime.UtcNow.ToString("yyyyMMdd");

                var entity = new TableEntity(partitionKey, Guid.NewGuid().ToString())
                {
                    { "Action", action },
                    { "Details", details },
                    { "Level", level },
                    { "Timestamp", DateTime.UtcNow },
                    { "JobId", jobId ?? 0 },
                    { "JobInstanceId", jobInstanceId ?? 0 }
                };
                await _logTableClient.AddEntityAsync(entity);
            }
            catch
            {
                // Fail silently if logging fails to avoid breaking the flow, or handle appropriately
            }
        }

        /// <summary>
        /// Gets the Job ID for a given Job Instance ID.
        /// </summary>
        /// <param name="jobInstanceId">The job instance ID</param>
        /// <returns>The Job ID, or null if not found</returns>
        public async Task<int?> GetJobIdFromInstanceIdAsync(int jobInstanceId)
        {
            using var context = CreateDbContext();
            var instance = await context.JobInstances
                .Include(i => i.JobSchedule)
                .FirstOrDefaultAsync(i => i.Id == jobInstanceId);

            return instance?.JobSchedule?.JobId;
        }

        /// <summary>
        /// Gets the latest job instance ID for a given job ID.
        /// </summary>
        /// <param name="jobId">The job ID to look up</param>
        /// <returns>The latest job instance ID, or null if not found</returns>
        public async Task<int?> GetLatestJobInstanceIdAsync(int jobId)
        {
            using var context = CreateDbContext();
            var latestInstance = await context.JobInstances
                .Include(i => i.JobSchedule)
                .Where(i => i.JobSchedule.JobId == jobId)
                .OrderByDescending(i => i.CreatedDate)
                .FirstOrDefaultAsync();

            return latestInstance?.Id;
        }

        /// <summary>
        /// Gets log entries for a specific job and job instance from Azure Table Storage.
        /// </summary>
        /// <param name="jobId">The job ID</param>
        /// <param name="jobInstanceId">The job instance ID</param>
        /// <param name="maxResults">Maximum number of results to return (default 100)</param>
        /// <returns>List of log entries</returns>
        public async Task<List<JobLogEntry>> GetLogsForJobInstanceAsync(int jobId, int jobInstanceId, int maxResults = 100)
        {
            var logs = new List<JobLogEntry>();
            try
            {
                string partitionKey = $"{jobId}-{jobInstanceId}";
                var queryResults = _logTableClient.QueryAsync<TableEntity>(
                    filter: $"PartitionKey eq '{partitionKey}'",
                    maxPerPage: maxResults);

                await foreach (var entity in queryResults)
                {
                    logs.Add(new JobLogEntry
                    {
                        PartitionKey = entity.PartitionKey,
                        RowKey = entity.RowKey,
                        Action = entity.GetString("Action"),
                        Details = entity.GetString("Details"),
                        Level = entity.GetString("Level"),
                        Timestamp = entity.GetDateTime("Timestamp") ?? DateTime.UtcNow,
                        JobId = entity.GetInt32("JobId") ?? 0,
                        JobInstanceId = entity.GetInt32("JobInstanceId") ?? 0
                    });
                }
            }
            catch
            {
                // Return empty list on error
            }
            return logs.OrderByDescending(l => l.Timestamp).Take(maxResults).ToList();
        }

        /// <summary>
        /// Gets logs for the latest job instance of a given job.
        /// </summary>
        /// <param name="jobId">The job ID</param>
        /// <param name="maxResults">Maximum number of results to return</param>
        /// <returns>List of log entries for the latest job instance</returns>
        public async Task<List<JobLogEntry>> GetLogsForLatestJobInstanceAsync(int jobId, int maxResults = 100)
        {
            var latestInstanceId = await GetLatestJobInstanceIdAsync(jobId);
            if (!latestInstanceId.HasValue)
            {
                return new List<JobLogEntry>();
            }
            return await GetLogsForJobInstanceAsync(jobId, latestInstanceId.Value, maxResults);
        }

        /// <summary>
        /// Gets all logs for a job across all its instances from Azure Table Storage.
        /// Partition keys follow the format {JobId}-{JobInstanceId}.
        /// </summary>
        /// <param name="jobId">The job ID</param>
        /// <param name="maxResults">Maximum number of results to return (default 500)</param>
        /// <returns>List of log entries sorted by timestamp descending</returns>
        public async Task<List<JobLogEntry>> GetAllLogsForJobAsync(
            int jobId,
            int maxResults = 500,
            CancellationToken cancellationToken = default)
        {
            var collector = new NewestLogCollector(maxResults);
            try
            {
                var queryResults = _queryLogEntries(
                    BuildJobPartitionRangeFilter(jobId),
                    null,
                    cancellationToken);

                await foreach (var entity in queryResults.WithCancellation(cancellationToken))
                {
                    collector.Add(MapJobLogEntry(entity));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Legacy callers rely on storage errors returning the rows collected so far.
            }

            return collector.ToNewestFirstList();
        }

        /// <summary>
        /// Gets the newest log entry for a single job instance.
        /// </summary>
        public async Task<JobLogEntry?> GetLatestLogForJobInstanceAsync(
            int jobId,
            int jobInstanceId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var collector = new NewestLogCollector(1);
            var queryResults = _queryLogEntries(
                $"PartitionKey eq '{jobId}-{jobInstanceId}'",
                1000,
                cancellationToken);

            await foreach (var entity in queryResults.WithCancellation(cancellationToken))
            {
                collector.Add(MapJobLogEntry(entity));
            }

            cancellationToken.ThrowIfCancellationRequested();
            return collector.ToNewestFirstList().FirstOrDefault();
        }

        /// <summary>
        /// Gets the newest logs for a set of jobs since the specified UTC timestamp.
        /// </summary>
        public async Task<JobLogQueryResult> GetLogsForJobsAsync(
            IReadOnlyCollection<int> jobIds,
            DateTime sinceUtc,
            int maxResults = 500,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(jobIds);
            cancellationToken.ThrowIfCancellationRequested();

            var distinctJobIds = jobIds.Distinct().ToList();
            var collector = new NewestLogCollector(maxResults);
            var failedJobIds = new ConcurrentDictionary<int, byte>();
            var timestamp = sinceUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken
            };

            await Parallel.ForEachAsync(distinctJobIds, options, async (jobId, token) =>
            {
                try
                {
                    var filter = $"{BuildJobPartitionRangeFilter(jobId)} and Timestamp ge datetime'{timestamp}'";
                    var queryResults = _queryLogEntries(filter, null, token);

                    await foreach (var entity in queryResults.WithCancellation(token))
                    {
                        collector.Add(MapJobLogEntry(entity));
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    token.ThrowIfCancellationRequested();
                    failedJobIds.TryAdd(jobId, 0);
                }
            });

            cancellationToken.ThrowIfCancellationRequested();
            return new JobLogQueryResult(
                collector.ToNewestFirstList(),
                distinctJobIds.Where(failedJobIds.ContainsKey).ToList());
        }

        /// <summary>
        /// Gets the latest single log entry for a specific job (for summary views).
        /// </summary>
        public async Task<JobLogEntry?> GetLatestLogForJobAsync(int jobId)
        {
            var logs = await GetAllLogsForJobAsync(jobId, 1);
            return logs.FirstOrDefault();
        }

        internal static string BuildJobPartitionRangeFilter(int jobId) =>
            $"PartitionKey ge '{jobId}-' and PartitionKey lt '{jobId}.'";

        private static JobLogEntry MapJobLogEntry(TableEntity entity) =>
            new()
            {
                PartitionKey = entity.PartitionKey,
                RowKey = entity.RowKey,
                Action = entity.GetString("Action"),
                Details = entity.GetString("Details"),
                Level = entity.GetString("Level"),
                Timestamp = entity.GetDateTime("Timestamp") ?? DateTime.UtcNow,
                JobId = entity.GetInt32("JobId") ?? 0,
                JobInstanceId = entity.GetInt32("JobInstanceId") ?? 0
            };

        /// <summary>
        /// Gets recent log entries across all jobs for the "All Logs" tab.
        /// </summary>
        public async Task<List<JobLogEntry>> GetRecentLogsAsync(int maxResults = 200)
        {
            var allLogs = new List<JobLogEntry>();
            try
            {
                // Filter to last 7 days so we scan only recent entries
                // Azure Table Storage returns entities ordered by PartitionKey/RowKey, not by timestamp,
                // so without a time filter we'd scan old entries first and miss the latest logs.
                var cutoff = DateTime.UtcNow.AddDays(-7).ToString("yyyy-MM-ddTHH:mm:ssZ");
                var filter = $"Timestamp ge datetime'{cutoff}'";
                var queryResults = _logTableClient.QueryAsync<TableEntity>(filter: filter);

                await foreach (var entity in queryResults)
                {
                    allLogs.Add(new JobLogEntry
                    {
                        PartitionKey = entity.PartitionKey,
                        RowKey = entity.RowKey,
                        Action = entity.GetString("Action"),
                        Details = entity.GetString("Details"),
                        Level = entity.GetString("Level"),
                        Timestamp = entity.GetDateTime("Timestamp") ?? DateTime.UtcNow,
                        JobId = entity.GetInt32("JobId") ?? 0,
                        JobInstanceId = entity.GetInt32("JobInstanceId") ?? 0
                    });
                }
            }
            catch
            {
                // Return empty list on error
            }
            return allLogs.OrderByDescending(l => l.Timestamp).Take(maxResults).ToList();
        }

        // #1 Create New Job
        public async Task<int> CreateNewJobAsync(Job job, string? jobGroupName = null, string? jobOrganizationName = null)
        {
            using var context = CreateDbContext();
            await LogAsync("CreateNewJob", $"Creating job {job.JobName}");

            // Organization
            jobOrganizationName ??= "Default";
            var org = await context.JobOrganizations.FirstOrDefaultAsync(o => o.OrganizationName == jobOrganizationName);
            if (org == null)
            {
                org = new JobOrganization
                {
                    OrganizationName = jobOrganizationName,
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "System"
                };
                context.JobOrganizations.Add(org);
                await context.SaveChangesAsync();
                await LogAsync("CreateNewJob", $"Created Organization {jobOrganizationName}");
            }
            job.JobOrganizationId = org.Id;

            // Job
            job.CreatedDate = DateTime.UtcNow;
            context.Jobs.Add(job);
            await context.SaveChangesAsync();

            // Group
            jobGroupName ??= "Default";
            var group = await context.JobGroups.FirstOrDefaultAsync(g => g.JobGroupName == jobGroupName);
            if (group == null)
            {
                group = new JobGroup
                {
                    JobGroupName = jobGroupName,
                    IsActive = true,
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "System"
                };
                context.JobGroups.Add(group);
                await context.SaveChangesAsync();
                await LogAsync("CreateNewJob", $"Created Group {jobGroupName}");
            }

            var jobJobGroup = new JobJobGroup
            {
                JobId = job.Id,
                JobGroupId = group.Id
            };
            context.JobJobGroups.Add(jobJobGroup);
            await context.SaveChangesAsync();

            await LogAsync("CreateNewJob", $"Job {job.JobName} created with ID {job.Id}");
            return job.Id;
        }

        // #2 Delete Job
        public async Task DeleteJobAsync(int jobId)
        {
            using var context = CreateDbContext();
            await LogAsync("DeleteJob", $"Deleting job {jobId}");

            var job = await context.Jobs
                .Include(j => j.JobSchedules)
                .Include(j => j.JobJobGroups)
                .Include(j => j.JobData)
                .FirstOrDefaultAsync(j => j.Id == jobId);

            if (job != null)
            {
                context.JobSchedules.RemoveRange(job.JobSchedules);
                context.JobJobGroups.RemoveRange(job.JobJobGroups);
                context.JobData.RemoveRange(job.JobData);
                context.Jobs.Remove(job);
                
                await context.SaveChangesAsync();
                await LogAsync("DeleteJob", $"Job {jobId} deleted");
            }
            else
            {
                await LogAsync("DeleteJob", $"Job {jobId} not found", "Warning");
            }
        }

        // #3 Create New Job Schedule
        public async Task<int> CreateNewJobScheduleAsync(JobSchedule schedule)
        {
            using var context = CreateDbContext();
            await LogAsync("CreateNewJobSchedule", $"Creating schedule for Job {schedule.JobId}");

            schedule.CreatedDate = DateTime.UtcNow;
            context.JobSchedules.Add(schedule);
            await context.SaveChangesAsync();

            await LogAsync("CreateNewJobSchedule", $"Schedule {schedule.Id} created");
            return schedule.Id;
        }

        // #4 Create New Job Instance
        public async Task<int> CreateNewJobInstanceAsync(int jobScheduleId)
        {
            using var context = CreateDbContext();
            await LogAsync("CreateNewJobInstance", $"Creating instance for Schedule {jobScheduleId}");

            var instance = new JobInstance
            {
                JobScheduleId = jobScheduleId,
                InProcess = false,
                HasError = false,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "System"
            };
            context.JobInstances.Add(instance);
            await context.SaveChangesAsync();

            // Add to Queue
            var message = System.Text.Json.JsonSerializer.Serialize(new { JobInstanceId = instance.Id });
            await _jobQueueClient.SendMessageAsync(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(message)));

            await LogAsync("CreateNewJobInstance", $"Instance {instance.Id} created and queued");
            return instance.Id;
        }

        // #5 Run Job
        public async Task RunJobAsync(int jobInstanceId)
        {
            using var context = CreateDbContext();
            await LogAsync("RunJob", $"Starting execution for Instance {jobInstanceId}");

            var instance = await context.JobInstances
                .Include(i => i.JobSchedule)
                .ThenInclude(s => s.Job)
                .ThenInclude(j => j.JobData)
                .FirstOrDefaultAsync(i => i.Id == jobInstanceId);

            if (instance == null)
            {
                await LogAsync("RunJob", $"Instance {jobInstanceId} not found", "Error");
                return;
            }

            instance.InProcess = true;
            await context.SaveChangesAsync();

            string tempDir = Path.Combine(Path.GetTempPath(), "BlazorDataOrchestrator", Guid.NewGuid().ToString());

            try
            {
                var job = instance.JobSchedule.Job;
                
                // Retrieve NuGet package
                // Assuming package name is in JobData or we use a convention.
                var packageNameDatum = job.JobData.FirstOrDefault(d => d.JobFieldDescription == "PackageName");
                string packageName = packageNameDatum?.JobStringValue ?? "DefaultPackage.nupkg";

                var blobClient = _packageContainerClient.GetBlobClient(packageName);
                if (!await blobClient.ExistsAsync())
                {
                     throw new Exception($"Package {packageName} not found in blob storage.");
                }

                Directory.CreateDirectory(tempDir);
                string packagePath = Path.Combine(tempDir, packageName);

                await blobClient.DownloadToAsync(packagePath);
                await LogAsync("RunJob", $"Downloaded package {packageName}");

                // Unzip
                ZipFile.ExtractToDirectory(packagePath, tempDir);
                await LogAsync("RunJob", $"Unzipped package to {tempDir}");

                // Execute
                string scriptPath = Path.Combine(tempDir, job.JobCodeFile);
                if (!File.Exists(scriptPath))
                {
                     var files = Directory.GetFiles(tempDir, job.JobCodeFile, SearchOption.AllDirectories);
                     if (files.Length > 0) scriptPath = files[0];
                     else throw new FileNotFoundException($"Script {job.JobCodeFile} not found in package.");
                }

                string extension = Path.GetExtension(scriptPath).ToLower();
                if (extension == ".cs")
                {
                    // Use CSScript
                    await LogAsync("RunJob", $"Executing C# script {scriptPath}");

                    var evaluator = CSScript.Evaluator;

                    // Security: Reject packages that contain .dll files.
                    // Only NuGet package dependencies (resolved via .nuspec) are allowed.
                    var dlls = Directory.GetFiles(tempDir, "*.dll", SearchOption.AllDirectories);
                    if (dlls.Length > 0)
                    {
                        var dllNames = string.Join(", ", dlls.Select(System.IO.Path.GetFileName));
                        await LogAsync("RunJob", $"Security: Rejected package containing .dll files: {dllNames}", "Error");
                        throw new InvalidOperationException($"Package contains .dll files which are not allowed. Use NuGet packages instead. Found: {dllNames}");
                    }
                    
                    // Load and execute
                    dynamic script = evaluator.LoadFile(scriptPath);
                    
                    // Let's try to find a static Main method in any type.
                    var asm = (System.Reflection.Assembly)script;
                    var entryPoint = asm.EntryPoint;
                    if (entryPoint != null)
                    {
                        var parameters = entryPoint.GetParameters().Length == 0 ? null : new object[] { new string[0] };
                        entryPoint.Invoke(null, parameters);
                    }
                    else
                    {
                        // Look for a static method "Run" or "Main" in any public type
                        bool executed = false;
                        foreach (var type in asm.GetExportedTypes())
                        {
                            var method = type.GetMethod("Main", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                            if (method == null) method = type.GetMethod("Run", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public);
                            
                            if (method != null)
                            {
                                var parameters = method.GetParameters().Length == 0 ? null : new object[] { new string[0] }; // Simplified
                                method.Invoke(null, parameters);
                                executed = true;
                                break;
                            }
                        }
                        
                        if (!executed)
                        {
                             await LogAsync("RunJob", "No entry point (Main/Run) found in C# script.", "Warning");
                        }
                    }
                }
                else if (extension == ".py")
                {
                    // Use CSSnakes
                    await LogAsync("RunJob", $"Executing Python script {scriptPath}");
                    
                    // Note: CSSnakes requires an initialized IPythonEnvironment.
                    // Since we don't have it injected here, we can't easily use it.
                    // This is a placeholder for where CSSnakes logic would go.
                    // Example:
                    // var env = ...; // Get environment
                    // env.RunScript(scriptPath);
                    
                    await LogAsync("RunJob", "Python execution requires configured CSSnakes environment.", "Warning");
                }

                await LogAsync("RunJob", $"Job {job.JobName} executed successfully");
                
                instance.InProcess = false;
                await context.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                await LogAsync("RunJob", $"Error executing job: {ex.Message}", "Error");
                instance.InProcess = false;
                instance.HasError = true;
                await context.SaveChangesAsync();
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
            }
        }

        /// <summary>
        /// Logs progress for a job instance. This method is designed to be called from dynamically executed job scripts.
        /// Writes to the console and, when a table connection string is supplied, to the JobLogs table with partition key "{JobId}-{JobInstanceId}".
        /// </summary>
        /// <param name="dbContext">The database context</param>
        /// <param name="jobInstanceId">The job instance ID</param>
        /// <param name="message">The log message</param>
        /// <param name="level">The log level (Info, Warning, Error, Debug)</param>
        /// <param name="tableConnectionString">Optional Azure Table Storage connection string for additional logging</param>
        public static async Task LogProgress(ApplicationDbContext? dbContext, int jobInstanceId, string message, string level, string? tableConnectionString = null)
        {
            Console.WriteLine($"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] [{level}] {message}");

            int jobId = 0;
            if (dbContext != null && jobInstanceId > 0)
            {
                try
                {
                    var instance = await dbContext.JobInstances
                        .Include(i => i.JobSchedule)
                        .FirstOrDefaultAsync(i => i.Id == jobInstanceId);

                    jobId = instance?.JobSchedule?.JobId ?? 0;                   
                }
                catch { /* Fail silently if logging fails */ }
            }

            // Log to Azure Table Storage with partition key "{JobId}-{JobInstanceId}"
            if (!string.IsNullOrEmpty(tableConnectionString) && jobId > 0)
            {
                try
                {
                    var tableServiceClient = new TableServiceClient(tableConnectionString);
                    var logTableClient = tableServiceClient.GetTableClient("JobLogs");
                    await logTableClient.CreateIfNotExistsAsync();

                    string partitionKey = $"{jobId}-{jobInstanceId}";
                    var entity = new TableEntity(partitionKey, Guid.NewGuid().ToString())
                    {
                        { "Action", "JobProgress" },
                        { "Details", message },
                        { "Level", level },
                        { "Timestamp", DateTime.UtcNow },
                        { "JobId", jobId },
                        { "JobInstanceId", jobInstanceId }
                    };
                    await logTableClient.AddEntityAsync(entity);
                }
                catch { /* Fail silently if table logging fails */ }
            }
        }

        /// <summary>
        /// Logs an error for a job instance. This method is designed to be called from dynamically executed job scripts.
        /// Writes to the console and, when a table connection string is supplied, to the JobLogs table with partition key "{JobId}-{JobInstanceId}".
        /// Also marks the job instance as failed.
        /// </summary>
        /// <param name="dbContext">The database context</param>
        /// <param name="jobInstanceId">The job instance ID</param>
        /// <param name="message">The error message</param>
        /// <param name="stackTrace">The stack trace</param>
        /// <param name="tableConnectionString">Optional Azure Table Storage connection string for additional logging</param>
        public static async Task LogError(ApplicationDbContext? dbContext, int jobInstanceId, string message, string? stackTrace, string? tableConnectionString = null)
        {
            Console.WriteLine($"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] [ERROR] {message}");

            int jobId = 0;
            if (dbContext != null && jobInstanceId > 0)
            {
                try
                {
                    var instance = await dbContext.JobInstances
                        .Include(i => i.JobSchedule)
                        .FirstOrDefaultAsync(i => i.Id == jobInstanceId);

                    if (instance != null)
                    {
                        jobId = instance.JobSchedule?.JobId ?? 0;
                        instance.HasError = true;
                        instance.UpdatedDate = DateTime.UtcNow;
                        instance.UpdatedBy = "JobExecutor";

                        await dbContext.SaveChangesAsync();
                    }
                }
                catch { /* Fail silently if logging fails */ }
            }

            // Also log to Azure Table Storage with partition key "{JobId}-{JobInstanceId}"
            if (!string.IsNullOrEmpty(tableConnectionString) && jobId > 0)
            {
                try
                {
                    var tableServiceClient = new TableServiceClient(tableConnectionString);
                    var logTableClient = tableServiceClient.GetTableClient("JobLogs");
                    await logTableClient.CreateIfNotExistsAsync();

                    string partitionKey = $"{jobId}-{jobInstanceId}";
                    var entity = new TableEntity(partitionKey, Guid.NewGuid().ToString())
                    {
                        { "Action", "JobError" },
                        { "Details", $"{message}\n{stackTrace}" },
                        { "Level", "Error" },
                        { "Timestamp", DateTime.UtcNow },
                        { "JobId", jobId },
                        { "JobInstanceId", jobInstanceId }
                    };
                    await logTableClient.AddEntityAsync(entity);
                }
                catch { /* Fail silently if table logging fails */ }
            }
        }

        /// <summary>
        /// Gets the job ID from a job instance ID.
        /// </summary>
        /// <param name="dbContext">The database context</param>
        /// <param name="jobInstanceId">The job instance ID</param>
        /// <returns>The job ID, or 0 if not found</returns>
        public static async Task<int> GetJobIdFromInstanceAsync(ApplicationDbContext dbContext, int jobInstanceId)
        {
            if (dbContext == null || jobInstanceId <= 0)
                return 0;

            try
            {
                var instance = await dbContext.JobInstances
                    .Include(i => i.JobSchedule)
                    .FirstOrDefaultAsync(i => i.Id == jobInstanceId);

                return instance?.JobSchedule?.JobId ?? 0;
            }
            catch
            {
                return 0;
            }
        }

        // #6 Create Designer Job Instance
        /// <summary>
        /// Creates a RunNow instance for a designer run, reusing the platform job the designer belongs to.
        /// </summary>
        /// <param name="jobName">The designer's entry-assembly name, usually "BlazorDataOrchestrator.&lt;name&gt;".</param>
        /// <param name="preferredJobId">LastJobId from the designer's configuration.json; wins when that job exists.</param>
        public async Task<int> CreateDesignerJobInstanceAsync(string jobName, int preferredJobId = 0)
        {
            using var context = CreateDbContext();
            await LogAsync("CreateDesignerJobInstance", $"Creating designer instance for Job {jobName} (preferred Job ID {preferredJobId})");

            // 1. Find the job, or create it
            var (job, created) = await ResolveDesignerJobAsync(context, jobName, preferredJobId);
            await LogAsync("CreateDesignerJobInstance", created
                ? $"Created Job {job.JobName} with ID {job.Id}"
                : $"Reusing Job {job.JobName} with ID {job.Id}", jobId: job.Id);

            // 2. Ensure Schedule exists
            var schedule = await context.JobSchedules.FirstOrDefaultAsync(s => s.JobId == job.Id && s.ScheduleName == "RunNow");
            if (schedule == null)
            {
                schedule = new JobSchedule
                {
                    JobId = job.Id,
                    ScheduleName = "RunNow",
                    Enabled = false, // Not a recurring schedule
                    InProcess = false,
                    HadError = false,
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "System"
                };
                context.JobSchedules.Add(schedule);
                await context.SaveChangesAsync();
                await LogAsync("CreateDesignerJobInstance", $"Created Schedule for Job {job.JobName}");
            }

            // 3. Create JobInstance
            var instance = new JobInstance
            {
                JobScheduleId = schedule.Id,
                AgentId = "-1",
                InProcess = true,
                HasError = false,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "Designer"
            };
            context.JobInstances.Add(instance);
            await context.SaveChangesAsync();

            await LogAsync("CreateDesignerJobInstance", $"Created Instance {instance.Id} with ScheduleId {schedule.Id}");
            return instance.Id;
        }

        private const string DesignerPrefix = "BlazorDataOrchestrator.";

        /// <summary>Removes the leading "BlazorDataOrchestrator." that generated designer projects add to the job name.</summary>
        internal static string StripDesignerPrefix(string jobName) =>
            jobName.StartsWith(DesignerPrefix, StringComparison.Ordinal) && jobName.Length > DesignerPrefix.Length
                ? jobName[DesignerPrefix.Length..]
                : jobName;

        /// <summary>
        /// Resolves the job for a designer run: preferred ID, then exact name, then unprefixed name.
        /// Only when none match is a job created, and it gets the unprefixed name.
        /// </summary>
        internal static async Task<(Job Job, bool Created)> ResolveDesignerJobAsync(ApplicationDbContext context, string jobName, int preferredJobId)
        {
            if (preferredJobId > 0)
            {
                var preferred = await context.Jobs.FirstOrDefaultAsync(j => j.Id == preferredJobId);
                if (preferred != null)
                    return (preferred, false);
            }

            var exact = await context.Jobs.FirstOrDefaultAsync(j => j.JobName == jobName);
            if (exact != null)
                return (exact, false);

            var unprefixedName = StripDesignerPrefix(jobName);
            if (unprefixedName != jobName)
            {
                var unprefixed = await context.Jobs.FirstOrDefaultAsync(j => j.JobName == unprefixedName);
                if (unprefixed != null)
                    return (unprefixed, false);
            }

            var org = await context.JobOrganizations.FirstOrDefaultAsync(o => o.OrganizationName == "Designer");
            if (org == null)
            {
                org = new JobOrganization
                {
                    OrganizationName = "Designer",
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "System"
                };
                context.JobOrganizations.Add(org);
                await context.SaveChangesAsync();
            }

            var job = new Job
            {
                JobName = unprefixedName,
                JobCodeFile = "Designer.cs", // Placeholder
                JobEnvironment = "Designer",
                JobOrganizationId = org.Id,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "Designer"
            };
            context.Jobs.Add(job);
            await context.SaveChangesAsync();
            return (job, true);
        }

        // #7 Complete Job Instance
        public async Task CompleteJobInstanceAsync(int jobInstanceId, bool hasError = false)
        {
            using var context = CreateDbContext();
            await LogAsync("CompleteJobInstance", $"Completing Instance {jobInstanceId} (Error: {hasError})");

            var instance = await context.JobInstances.FirstOrDefaultAsync(i => i.Id == jobInstanceId);
            if (instance != null)
            {
                instance.InProcess = false;
                instance.HasError = hasError;
                instance.UpdatedDate = DateTime.UtcNow;
                instance.UpdatedBy = "Designer";
                await context.SaveChangesAsync();
                await LogAsync("CompleteJobInstance", $"Instance {jobInstanceId} completed");
            }
            else
            {
                await LogAsync("CompleteJobInstance", $"Instance {jobInstanceId} not found", "Warning");
            }
        }

        // #8 Upload Job Package
        /// <summary>
        /// Uploads a NuGet package for a job to Azure Blob Storage.
        /// Updates the Job.JobCodeFile with the unique blob name.
        /// </summary>
        /// <param name="jobId">The job ID</param>
        /// <param name="fileStream">The file stream to upload</param>
        /// <param name="fileName">The original filename</param>
        /// <returns>The unique blob name stored in Job.JobCodeFile</returns>
        public Task<string> UploadJobPackageAsync(int jobId, Stream fileStream, string fileName) =>
            UploadJobPackageAsync(
                jobId,
                fileStream,
                fileName,
                new PackageVersionContext(PackageVersionSources.Upload));

        public async Task<string> UploadJobPackageAsync(
            int jobId,
            Stream fileStream,
            string fileName,
            PackageVersionContext version)
        {
            ArgumentNullException.ThrowIfNull(fileStream);
            ArgumentNullException.ThrowIfNull(fileName);
            ArgumentNullException.ThrowIfNull(version);

            using var context = CreateDbContext();
            await LogAsync("UploadJobPackage", $"Uploading package for Job {jobId}: {fileName}", jobId: jobId);

            var job = await context.Jobs.FirstOrDefaultAsync(j => j.Id == jobId);
            if (job == null)
            {
                throw new ArgumentException($"Job {jobId} not found.");
            }

            // Generate unique filename: {JobId}_{Guid}_{timestamp}.nupkg
            var extension = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(extension))
            {
                extension = ".nupkg";
            }

            var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            var uniqueName = $"{jobId}_{Guid.NewGuid():N}_{timestamp}{extension}";

            // Reset stream position if possible
            if (fileStream.CanSeek)
            {
                fileStream.Position = 0;
            }

            // Stored packages carry blank reserved connection strings; the Agent injects host values at run time.
            var (stampedStream, stampResult) = await PackageAppSettingsStamper.StampAsync(fileStream, ReservedConnectionStrings.Empty);

            await using (stampedStream)
            {
                foreach (var warning in stampResult.Warnings)
                {
                    await LogAsync("UploadJobPackage", warning, "Warning", jobId: jobId);
                }

                if (stampResult.StampedFiles.Count > 0)
                {
                    await LogAsync("UploadJobPackage", $"Blanked reserved connection strings in: {string.Join(", ", stampResult.StampedFiles)}", jobId: jobId);
                }

                if (stampResult.CreatedFiles.Count > 0)
                {
                    await LogAsync("UploadJobPackage", $"Created missing appsettings files: {string.Join(", ", stampResult.CreatedFiles)}", jobId: jobId);
                }

                var sizeBytes = stampedStream.CanSeek ? stampedStream.Length : (long?)null;
                if (_packageWriteCoordinator is null)
                {
                    throw new InvalidOperationException("Package writing is unavailable for this JobManager instance.");
                }

                await _packageWriteCoordinator.WriteAsync(
                    jobId,
                    job.JobCodeFile,
                    uniqueName,
                    stampedStream,
                    fileName,
                    sizeBytes,
                    version,
                    KeepPackageHistory,
                    MaxPackageVersionsPerJob);
            }

            await LogAsync("UploadJobPackage", $"Package uploaded: {uniqueName}", jobId: jobId);
            return uniqueName;
        }

        public async Task<IReadOnlyList<JobPackageVersion>> GetPackageVersionsAsync(
            int jobId,
            CancellationToken ct = default) =>
            _packageVersionStore is null
                ? []
                : await _packageVersionStore.ListAsync(jobId, ct);

        public async Task<PackageVersionDownload?> DownloadPackageVersionAsync(
            int jobId,
            string versionId,
            CancellationToken ct = default)
        {
            if (!JobPackageVersionStore.IsValidVersionId(versionId) || _packageVersionStore is null)
            {
                return null;
            }

            var version = await _packageVersionStore.GetAsync(jobId, versionId, ct);
            if (version is null)
            {
                return null;
            }

            var blob = _packageContainerClient.GetBlobClient(version.BlobName);
            if (!await blob.ExistsAsync(ct))
            {
                return null;
            }

            var content = new MemoryStream();
            try
            {
                await blob.DownloadToAsync(content, ct);
                content.Position = 0;
                return new PackageVersionDownload(version, content);
            }
            catch
            {
                await content.DisposeAsync();
                throw;
            }
        }

        public async Task<string> RevertJobPackageAsync(
            int jobId,
            string versionId,
            PackageVersionContext version,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(version);
            if (!JobPackageVersionStore.IsValidVersionId(versionId))
            {
                throw new ArgumentException("Invalid package version id.", nameof(versionId));
            }

            if (_packageVersionStore is null)
            {
                throw new KeyNotFoundException($"Package version {versionId} was not found.");
            }

            var storedVersion = await _packageVersionStore.GetAsync(jobId, versionId, ct);
            if (storedVersion is null)
            {
                throw new KeyNotFoundException($"Package version {versionId} was not found.");
            }

            var currentBlob = await ReadJobCodeFileFreshAsync(jobId, ct);
            if (string.Equals(currentBlob, storedVersion.BlobName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The selected package version is already current.");
            }

            var download = await DownloadPackageVersionAsync(jobId, versionId, ct);
            if (download is null)
            {
                throw new FileNotFoundException(
                    $"The package blob for version {versionId} no longer exists.",
                    storedVersion.BlobName);
            }

            await using (download.Content)
            {
                return await UploadJobPackageAsync(
                    jobId,
                    download.Content,
                    storedVersion.OriginalFileName,
                    version with
                    {
                        Source = PackageVersionSources.Revert,
                        RevertedFromVersionId = versionId
                    });
            }
        }

        /// <summary>
        /// Gets the code file (blob name) for a job.
        /// </summary>
        /// <param name="jobId">The job ID</param>
        /// <returns>The blob name of the job's code file, or null if not set</returns>
        public async Task<string?> GetJobCodeFileAsync(int jobId)
        {
            using var context = CreateDbContext();
            var job = await context.Jobs.FirstOrDefaultAsync(j => j.Id == jobId);
            return job?.JobCodeFile;
        }

        /// <summary>
        /// Returns true when the code file refers to a real package that exists in blob storage.
        /// </summary>
        public async Task<bool> JobPackageExistsAsync(string? jobCodeFile)
        {
            if (string.IsNullOrWhiteSpace(jobCodeFile)) return false;

            try
            {
                return await _packageContainerClient.GetBlobClient(jobCodeFile).ExistsAsync();
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Downloads a job's NuGet package from blob storage.
        /// </summary>
        /// <param name="jobId">The job ID</param>
        /// <returns>A stream containing the package, or null if not found</returns>
        public async Task<Stream?> DownloadJobPackageAsync(int jobId)
        {
            using var context = CreateDbContext();
            var job = await context.Jobs.FirstOrDefaultAsync(j => j.Id == jobId);
            
            if (job == null || string.IsNullOrEmpty(job.JobCodeFile))
            {
                return null;
            }

            try
            {
                var blobClient = _packageContainerClient.GetBlobClient(job.JobCodeFile);
                
                if (!await blobClient.ExistsAsync())
                {
                    return null;
                }

                var memoryStream = new MemoryStream();
                await blobClient.DownloadToAsync(memoryStream);
                memoryStream.Position = 0;
                
                await LogAsync("DownloadJobPackage", $"Downloaded package: {job.JobCodeFile}", jobId: jobId);
                return memoryStream;
            }
            catch (Exception ex)
            {
                await LogAsync("DownloadJobPackage", $"Error downloading package: {ex.Message}", "Error", jobId: jobId);
                return null;
            }
        }

        /// <summary>
        /// Rewrites every stored job package so its reserved connection strings are blank.
        /// Packages uploaded before this change carried the host's live values.
        /// </summary>
        /// <returns>The number of packages rewritten.</returns>
        public async Task<int> BlankReservedConnectionStringsInStoredPackagesAsync(CancellationToken cancellationToken = default)
        {
            if (!await _packageContainerClient.ExistsAsync(cancellationToken))
            {
                return 0;
            }

            var rewritten = 0;
            await foreach (var item in _packageContainerClient.GetBlobsAsync(cancellationToken: cancellationToken))
            {
                var extension = Path.GetExtension(item.Name);
                if (!string.Equals(extension, ".nupkg", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var blobClient = _packageContainerClient.GetBlobClient(item.Name);
                using var original = new MemoryStream();
                await blobClient.DownloadToAsync(original, cancellationToken);

                var (stampedStream, stampResult) = await PackageAppSettingsStamper.StampAsync(original, ReservedConnectionStrings.Empty);
                await using (stampedStream)
                {
                    if (stampResult.StampedFiles.Count == 0 && stampResult.CreatedFiles.Count == 0)
                    {
                        continue;
                    }

                    await blobClient.UploadAsync(stampedStream, new Azure.Storage.Blobs.Models.BlobUploadOptions
                    {
                        HttpHeaders = new Azure.Storage.Blobs.Models.BlobHttpHeaders { ContentType = "application/octet-stream" }
                    }, cancellationToken);
                    rewritten++;
                }
            }

            await LogAsync("BlankStoredPackageSecrets", $"Blanked reserved connection strings in {rewritten} stored package(s).");
            return rewritten;
        }

        // #9 Run Job Now
        /// <summary>
        /// Triggers immediate execution of a job by creating a JobInstance and sending a queue message.
        /// Dynamically routes to the appropriate Azure Queue based on job configuration.
        /// </summary>
        /// <param name="jobId">The job ID to run</param>
        /// <param name="allowDisabled">When true, runs the job even if it is disabled (code editor test runs)</param>
        /// <returns>The created JobInstance ID</returns>
        public async Task<int> RunJobNowAsync(int jobId, bool allowDisabled = false)
        {
            using var context = CreateDbContext();
            await LogAsync("RunJobNow", $"Triggering immediate run for Job {jobId}", jobId: jobId);

            var job = await context.Jobs
                .Include(j => j.JobSchedules)
                .Include(j => j.JobQueueNavigation)
                .FirstOrDefaultAsync(j => j.Id == jobId);

            if (job == null)
            {
                throw new ArgumentException($"Job {jobId} not found.");
            }

            if (!job.JobEnabled && !allowDisabled)
            {
                throw new InvalidOperationException($"Job {jobId} is disabled.");
            }

            // Get or create a schedule
            var schedule = job.JobSchedules.Where(x => x.ScheduleName == "RunNow").FirstOrDefault();
            if (schedule == null)
            {
                // Create a default "Run Now" schedule
                schedule = new JobSchedule
                {
                    JobId = jobId,
                    ScheduleName = "RunNow",
                    Enabled = false, // Not a recurring schedule
                    InProcess = false,
                    HadError = false,
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "System"
                };
                context.JobSchedules.Add(schedule);
                await context.SaveChangesAsync();
                await LogAsync("RunJobNow", $"Created default schedule for Job {jobId}", jobId: jobId);
            }

            // Create JobInstance
            var instance = new JobInstance
            {
                JobScheduleId = schedule.Id,
                InProcess = false, // Will be set to true when agent picks it up
                HasError = false,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "System"
            };
            context.JobInstances.Add(instance);
            await context.SaveChangesAsync();

            await LogAsync("RunJobNow", $"Created JobInstance {instance.Id}", jobId: jobId, jobInstanceId: instance.Id);

            // Determine target queue name
            var targetQueueName = job.JobQueueNavigation?.QueueName ?? "default";
            await LogAsync("RunJobNow", $"Target queue: {targetQueueName}", jobId: jobId, jobInstanceId: instance.Id);

            // Get or create the target queue client
            var targetQueueClient = _queueServiceClient!.GetQueueClient(targetQueueName);
            await targetQueueClient.CreateIfNotExistsAsync();

            // Create and send queue message with environment and queue name
            var queueMessage = new JobQueueMessage
            {
                JobInstanceId = instance.Id,
                JobId = jobId,
                QueuedAt = DateTime.UtcNow,
                JobEnvironment = job.JobEnvironment,
                JobQueueName = targetQueueName
            };

            var messageJson = JsonSerializer.Serialize(queueMessage);
            var messageBytes = System.Text.Encoding.UTF8.GetBytes(messageJson);
            var base64Message = Convert.ToBase64String(messageBytes);

            await targetQueueClient.SendMessageAsync(base64Message);

            await LogAsync("RunJobNow", $"Queue message sent to '{targetQueueName}' for JobInstance {instance.Id}", jobId: jobId, jobInstanceId: instance.Id);
            return instance.Id;
        }

        /// <summary>
        /// Triggers immediate execution of a job via webhook, passing webhook parameters to the queue message.
        /// Dynamically routes to the appropriate Azure Queue based on job configuration.
        /// </summary>
        /// <param name="jobId">The job ID to run</param>
        /// <param name="webhookParameters">Optional parameters passed via webhook query string or body</param>
        /// <returns>The created JobInstance ID</returns>
        public async Task<int> RunJobNowWithWebhookAsync(int jobId, string? webhookParameters)
        {
            // Update webhookParameters to remove "webAPIParameter="
            if (!string.IsNullOrEmpty(webhookParameters) && webhookParameters.StartsWith("webAPIParameter="))
            {
                webhookParameters = Uri.UnescapeDataString(webhookParameters.Substring("webAPIParameter=".Length));
            }

            using var context = CreateDbContext();
            await LogAsync("WebhookTrigger", $"Webhook triggered for Job {jobId}", jobId: jobId);

            var job = await context.Jobs
                .Include(j => j.JobSchedules)
                .Include(j => j.JobQueueNavigation)
                .FirstOrDefaultAsync(j => j.Id == jobId);

            if (job == null)
            {
                throw new InvalidOperationException($"Job {jobId} not found.");
            }

            if (!job.JobEnabled)
            {
                throw new InvalidOperationException($"Job {jobId} is disabled.");
            }

            // Get or create a schedule for webhook-triggered runs
            var schedule = job.JobSchedules.Where(x => x.ScheduleName == "RunNow").FirstOrDefault();
            if (schedule == null)
            {
                schedule = new JobSchedule
                {
                    JobId = jobId,
                    ScheduleName = "RunNow",
                    Enabled = false, // Not a recurring schedule
                    InProcess = false,
                    HadError = false,
                    CreatedDate = DateTime.UtcNow,
                    CreatedBy = "System"
                };
                context.JobSchedules.Add(schedule);
                await context.SaveChangesAsync();
                await LogAsync("WebhookTrigger", $"Created webhook schedule for Job {jobId}", jobId: jobId);
            }

            // Create JobInstance
            var instance = new JobInstance
            {
                JobScheduleId = schedule.Id,
                InProcess = false,
                HasError = false,
                CreatedDate = DateTime.UtcNow,
                CreatedBy = "Webhook"
            };
            context.JobInstances.Add(instance);
            await context.SaveChangesAsync();

            await LogAsync("WebhookTrigger", $"Created JobInstance {instance.Id}", jobId: jobId, jobInstanceId: instance.Id);

            // Determine target queue name
            var targetQueueName = job.JobQueueNavigation?.QueueName ?? "default";
            await LogAsync("WebhookTrigger", $"Target queue: {targetQueueName}", jobId: jobId, jobInstanceId: instance.Id);

            // Get or create the target queue client
            var targetQueueClient = _queueServiceClient!.GetQueueClient(targetQueueName);
            await targetQueueClient.CreateIfNotExistsAsync();

            // Create and send queue message with webhook parameters
            var queueMessage = new JobQueueMessage
            {
                JobInstanceId = instance.Id,
                JobId = jobId,
                QueuedAt = DateTime.UtcNow,
                JobEnvironment = job.JobEnvironment,
                JobQueueName = targetQueueName,
                WebhookParameters = webhookParameters
            };

            var messageJson = JsonSerializer.Serialize(queueMessage);
            var messageBytes = System.Text.Encoding.UTF8.GetBytes(messageJson);
            var base64Message = Convert.ToBase64String(messageBytes);

            await targetQueueClient.SendMessageAsync(base64Message);

            await LogAsync("WebhookTrigger", $"Queue message sent with webhook parameters: {webhookParameters ?? "(none)"}", jobId: jobId, jobInstanceId: instance.Id);
            return instance.Id;
        }

        // #10 Process Job Instance (called by Agent)
        /// <summary>
        /// Processes a job instance: downloads package, validates, executes code, logs results.
        /// This is the main entry point called by the Agent worker.
        /// </summary>
        /// <param name="jobInstanceId">The job instance ID to process</param>
        /// <param name="packageProcessor">The package processor service</param>
        /// <param name="codeExecutor">The code executor service</param>
        /// <param name="agentId">Optional agent identifier</param>
        /// <param name="jobEnvironment">Optional environment override from queue message</param>
        /// <param name="webhookParameters">Optional webhook parameters passed when triggered via webhook</param>
        public async Task ProcessJobInstanceAsync(
            int jobInstanceId,
            PackageProcessorService packageProcessor,
            CodeExecutorService codeExecutor,
            string? agentId = null,
            string? jobEnvironment = null,
            string? webhookParameters = null)
        {
            using var context = CreateDbContext();
            await LogAsync("ProcessJobInstance", $"Processing JobInstance {jobInstanceId}", jobInstanceId: jobInstanceId);

            var instance = await context.JobInstances
                .Include(i => i.JobSchedule)
                .ThenInclude(s => s.Job)
                .FirstOrDefaultAsync(i => i.Id == jobInstanceId);

            if (instance == null)
            {
                await LogAsync("ProcessJobInstance", $"JobInstance {jobInstanceId} not found", "Error", jobInstanceId: jobInstanceId);
                return;
            }

            var job = instance.JobSchedule?.Job;
            if (job == null)
            {
                await LogAsync("ProcessJobInstance", $"Job not found for JobInstance {jobInstanceId}", "Error", jobInstanceId: jobInstanceId);
                return;
            }

            var jobId = job.Id;
            // Use the environment from queue message, or fall back to job configuration
            var effectiveEnvironment = JobEnvironments.Normalize(jobEnvironment ?? job.JobEnvironment);
            var rawEnvironment = jobEnvironment ?? job.JobEnvironment;
            if (!JobEnvironments.IsRecognized(rawEnvironment))
            {
                await LogAsync("ProcessJobInstance", $"Unrecognized job environment '{rawEnvironment}'. Defaulting to '{JobEnvironments.Default}'.", "Warning", jobId: jobId, jobInstanceId: jobInstanceId);
            }
            await LogAsync("ProcessJobInstance", $"Processing Job {job.JobName} (ID: {jobId}) with Environment: {effectiveEnvironment}", jobId: jobId, jobInstanceId: jobInstanceId);

            // Mark as in process
            instance.InProcess = true;
            instance.AgentId = agentId;
            await context.SaveChangesAsync();

            string tempDir = Path.Combine(Path.GetTempPath(), "BlazorDataOrchestrator", Guid.NewGuid().ToString());

            try
            {
                // Check if job has a package
                if (string.IsNullOrEmpty(job.JobCodeFile))
                {
                    throw new InvalidOperationException($"Job {jobId} has no code package uploaded.");
                }

                await LogAsync("ProcessJobInstance", $"Downloading package: {job.JobCodeFile}", jobId: jobId, jobInstanceId: jobInstanceId);

                // Download and extract package
                var downloaded = await packageProcessor.DownloadAndExtractPackageAsync(job.JobCodeFile, tempDir);
                if (!downloaded)
                {
                    throw new FileNotFoundException($"Package {job.JobCodeFile} not found in blob storage.");
                }

                await LogAsync("ProcessJobInstance", $"Package extracted to {tempDir}", jobId: jobId, jobInstanceId: jobInstanceId);

                // Validate package structure
                var validation = await packageProcessor.ValidateNuSpecAsync(tempDir);
                if (!validation.IsValid)
                {
                    var errors = string.Join("; ", validation.Errors);
                    throw new InvalidOperationException($"Package validation failed: {errors}");
                }

                foreach (var warning in validation.Warnings)
                {
                    await LogAsync("ProcessJobInstance", $"Warning: {warning}", "Warning", jobId: jobId, jobInstanceId: jobInstanceId);
                }

                // Get configuration
                var config = await packageProcessor.GetConfigurationAsync(tempDir);
                await LogAsync("ProcessJobInstance", $"Selected language: {config.SelectedLanguage}", jobId: jobId, jobInstanceId: jobInstanceId);

                // Read appsettings from the package: base + environment overlay, host-owned reserved keys applied last
                var appSettingsJson = await ReadPackagedAppSettingsAsync(tempDir, effectiveEnvironment, jobId, jobInstanceId);

                // Log webhook parameters if present
                if (!string.IsNullOrEmpty(webhookParameters))
                {
                    await LogAsync("ProcessJobInstance", $"Webhook parameters: {webhookParameters}", jobId: jobId, jobInstanceId: jobInstanceId);
                }

                // Create execution context
                var executionContext = new JobExecutionContext
                {
                    JobId = jobId,
                    JobInstanceId = jobInstanceId,
                    JobScheduleId = instance.JobScheduleId,
                    SelectedLanguage = config.SelectedLanguage,
                    AppSettingsJson = appSettingsJson,
                    SqlConnectionString = _sqlConnectionString,
                    TableConnectionString = _tableConnectionString,
                    AgentId = agentId,
                    Environment = effectiveEnvironment,
                    WebAPIParameter = webhookParameters ?? string.Empty
                };

                // Execute code
                await LogAsync("ProcessJobInstance", "Starting code execution...", jobId: jobId, jobInstanceId: jobInstanceId);
                var result = await codeExecutor.ExecuteAsync(tempDir, executionContext);

                // Log execution results
                foreach (var log in result.Logs)
                {
                    await LogAsync("JobExecution", log, jobId: jobId, jobInstanceId: jobInstanceId);
                }

                if (result.Success)
                {
                    await LogAsync("ProcessJobInstance", $"Job completed successfully in {result.Duration.TotalSeconds:F2} seconds", jobId: jobId, jobInstanceId: jobInstanceId);
                    instance.HasError = false;
                }
                else
                {
                    await LogAsync("ProcessJobInstance", $"Job failed: {result.ErrorMessage}", "Error", jobId: jobId, jobInstanceId: jobInstanceId);
                    if (!string.IsNullOrEmpty(result.StackTrace))
                    {
                        await LogAsync("ProcessJobInstance", $"Stack trace: {result.StackTrace}", "Error", jobId: jobId, jobInstanceId: jobInstanceId);
                    }
                    instance.HasError = true;
                }

                instance.InProcess = false;
                instance.UpdatedDate = DateTime.UtcNow;
                instance.UpdatedBy = agentId ?? "Agent";
                await context.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                await LogAsync("ProcessJobInstance", $"Error: {ex.Message}", "Error", jobId: jobId, jobInstanceId: jobInstanceId);
                
                instance.InProcess = false;
                instance.HasError = true;
                instance.UpdatedDate = DateTime.UtcNow;
                instance.UpdatedBy = agentId ?? "Agent";
                await context.SaveChangesAsync();

                throw; // Re-throw so caller can handle
            }
            finally
            {
                // Clean up temp directory
                if (Directory.Exists(tempDir))
                {
                    try { Directory.Delete(tempDir, true); } catch { }
                }
            }
        }

        // #11 Get Job Details
        /// <summary>
        /// Gets a job with its schedules and parameters.
        /// </summary>
        /// <param name="jobId">The job ID</param>
        /// <returns>The job with related data, or null if not found</returns>
        public async Task<Job?> GetJobAsync(int jobId)
        {
            using var context = CreateDbContext();
            return await context.Jobs
                .Include(j => j.JobSchedules)
                .Include(j => j.JobData)
                .Include(j => j.JobOrganization)
                .FirstOrDefaultAsync(j => j.Id == jobId);
        }

        // #12 Update Job Code File
        /// <summary>
        /// Updates just the JobCodeFile field for a job.
        /// </summary>
        /// <param name="jobId">The job ID</param>
        /// <param name="codeFileName">The new code file name (blob name)</param>
        [Obsolete("Use UploadJobPackageAsync; direct pointer writes break package version pruning.")]
        public Task UpdateJobCodeFileAsync(int jobId, string codeFileName) =>
            throw new NotSupportedException("Direct JobCodeFile updates are not supported. Use UploadJobPackageAsync.");

        // #13 Read Packaged AppSettings
        /// <summary>
        /// Resolves the effective appsettings for the job: appsettings.json deep-merged with
        /// appsettings.{Environment}.json, with the four reserved connection strings taken from the host.
        /// </summary>
        /// <remarks>Only file names and key names are logged; resolved values are never written to the log.</remarks>
        private async Task<string> ReadPackagedAppSettingsAsync(string tempDir, string environment, int jobId, int jobInstanceId)
        {
            var resolution = AppSettingsResolver.Resolve(tempDir, environment, _reserved);

            foreach (var warning in resolution.Warnings)
            {
                await LogAsync("ProcessJobInstance", warning, "Warning", jobId: jobId, jobInstanceId: jobInstanceId);
            }

            if (resolution.IsFatal)
            {
                await LogAsync("ProcessJobInstance", resolution.FatalReason ?? "AppSettings resolution failed.", "Error", jobId: jobId, jobInstanceId: jobInstanceId);
                throw new InvalidOperationException(resolution.FatalReason ?? "AppSettings resolution failed.");
            }

            await LogAsync(
                "ProcessJobInstance",
                $"AppSettings resolved for '{JobEnvironments.Normalize(environment)}' using base '{resolution.BaseFileUsed ?? "(none)"}' and overlay '{resolution.OverlayFileUsed ?? "(none)"}'",
                jobId: jobId,
                jobInstanceId: jobInstanceId);

            return resolution.Json;
        }
    }
}

