using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Estranged.Lfs.Data.Entities;

namespace Estranged.Lfs.Data
{
    /// <summary>
    /// Brings objects a repository's storage lacks in from the repository's
    /// upstream LFS server. Each object's outcome is an HTTP status: 200 once
    /// stored, 404 when the upstream does not have it, 509 when the upstream's
    /// bandwidth quota is exhausted, 502 when what the upstream served did not
    /// match the object's OID and size.
    /// </summary>
    public interface IObjectFiller
    {
        Task<IReadOnlyDictionary<string, int>> FillAsync(IReadOnlyList<RequestObject> objects, CancellationToken token);
    }

    /// <summary>The upstream asked to be retried no sooner than <see cref="RetryAfter"/>.</summary>
    public sealed class UpstreamRateLimitedException : Exception
    {
        public string Upstream { get; }
        public TimeSpan RetryAfter { get; }

        public UpstreamRateLimitedException(string upstream, TimeSpan retryAfter)
            : base($"{upstream} is rate limiting requests.")
        {
            Upstream = upstream;
            RetryAfter = retryAfter;
        }
    }
}
