using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;

namespace Estranged.Lfs.Hosting.AspNet
{
    public class Program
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
