using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;

namespace Estranged.Lfs.Hosting.Lambda
{
    public class LocalEntryPoint
    {
        public static void Main(string[] args)
        {
            Host.CreateDefaultBuilder(args)
                .ConfigureWebHostDefaults(webBuilder => webBuilder.UseStartup<Startup>())
                .Build()
                .Run();
        }
    }
}
