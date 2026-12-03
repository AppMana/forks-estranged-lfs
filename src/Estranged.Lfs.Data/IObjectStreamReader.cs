using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Estranged.Lfs.Data
{
    public interface IObjectStreamReader
    {
        Task<Stream> OpenReadAsync(string oid, CancellationToken token);
    }
}
