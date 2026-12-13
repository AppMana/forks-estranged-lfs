using Estranged.Lfs.Api.Entities;
using Estranged.Lfs.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Estranged.Lfs.Api.Controllers
{
    [Route("{org}/{repo}/objects")]
    public class ObjectsController : ControllerBase
    {
        public static readonly ActivitySource Telemetry = new("Estranged.Lfs.Api");

        private readonly IObjectManager objectManager;
        private readonly ILogger<ObjectsController> logger;
        private readonly LfsBatchOptions options;

        public ObjectsController(IObjectManager objectManager, ILogger<ObjectsController> logger, LfsBatchOptions options = null)
        {
            this.objectManager = objectManager;
            this.logger = logger;
            this.options = options ?? new LfsBatchOptions();
        }

        [HttpPost("batch")]
        public async Task<ActionResult<BatchResponse>> BatchAsync(string org, string repo, [FromBody] BatchRequest request)
        {
            if (request?.Objects == null || request.Operation != LfsOperation.Upload && request.Operation != LfsOperation.Download)
            {
                return LfsResults.Error(StatusCodes.Status422UnprocessableEntity, "A batch request needs an upload or download operation and a list of objects.");
            }

            string operation = request.Operation == LfsOperation.Upload ? "upload" : "download";
            int objectCount = request.Objects.Count;
            CancellationToken aborted = HttpContext.RequestAborted;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(aborted);
            budget.CancelAfter(options.RequestBudget);
            using var batch = Telemetry.StartActivity("lfs.batch.storage");
            batch?.SetTag("lfs.operation", operation);
            batch?.SetTag("lfs.objects", objectCount);
            try
            {
                var objects = await Unrecorded(() => request.Operation == LfsOperation.Upload
                    ? objectManager.UploadObjects(request.Objects, budget.Token)
                    : objectManager.DownloadObjects(request.Objects, budget.Token)).ConfigureAwait(false);
                // Only basic transfer actions are issued.
                return new BatchResponse { Transfer = "basic", Objects = objects };
            }
            catch (TransientUpstreamException exception)
            {
                batch?.SetStatus(ActivityStatusCode.Error);
                logger.LogWarning(exception, "Batch {Operation} of {ObjectCount} objects for {Org}/{Repo} could not reach {Upstream}; asking the client to retry",
                    operation, objectCount, org, repo, exception.Upstream);
                return LfsResults.RetryLater(HttpContext, options, "Storage is temporarily unavailable.");
            }
            catch (OperationCanceledException exception) when (budget.IsCancellationRequested && !aborted.IsCancellationRequested)
            {
                batch?.SetStatus(ActivityStatusCode.Error);
                logger.LogWarning(exception, "Batch {Operation} of {ObjectCount} objects for {Org}/{Repo} exceeded its {Budget} budget; asking the client to retry",
                    operation, objectCount, org, repo, options.RequestBudget);
                return LfsResults.RetryLater(HttpContext, options, "Storage did not answer in time.");
            }
            catch (OperationCanceledException) when (aborted.IsCancellationRequested)
            {
                logger.LogDebug("Client disconnected during batch {Operation} of {ObjectCount} objects for {Org}/{Repo}", operation, objectCount, org, repo);
                return StatusCode(StatusCodes.Status499ClientClosedRequest);
            }
            catch (UnauthorizedAccessException exception)
            {
                batch?.SetStatus(ActivityStatusCode.Error);
                logger.LogWarning(exception, "Batch {Operation} of {ObjectCount} objects for {Org}/{Repo} was denied by repository storage",
                    operation, objectCount, org, repo);
                return LfsResults.Error(StatusCodes.Status403Forbidden, "Repository storage denied access.");
            }
            catch (Exception exception)
            {
                batch?.SetStatus(ActivityStatusCode.Error);
                logger.LogError(exception, "Batch {Operation} of {ObjectCount} objects for {Org}/{Repo} failed",
                    operation, objectCount, org, repo);
                throw;
            }
        }

        // The per-object storage checks of a batch (one HEAD and query per object,
        // most answering 404) run in an unrecorded context of the batch's trace:
        // a parent-based sampler drops their spans and the storage servers they
        // call receive an unsampled traceparent, so the batch span stands for them.
        static async Task<T> Unrecorded<T>(Func<Task<T>> work)
        {
            var parent = Activity.Current;
            if (parent == null)
                return await work().ConfigureAwait(false);
            using var unrecorded = new Activity("lfs.batch.storage.calls");
            unrecorded.SetParentId(parent.TraceId, parent.SpanId, ActivityTraceFlags.None);
            unrecorded.Start();
            return await work().ConfigureAwait(false);
        }
    }
}
