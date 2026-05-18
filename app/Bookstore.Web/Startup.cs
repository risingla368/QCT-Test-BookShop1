using Microsoft.Extensions.Configuration;

namespace Bookstore.Web
{
    /// <summary>
    /// Retained as a static configuration accessor used by legacy helpers
    /// (e.g. BookstoreConfiguration, App_Start classes) that resolve settings
    /// via ConfigurationManager.Configuration rather than constructor injection.
    /// All real startup logic has been migrated to Program.cs.
    /// </summary>
    public class ConfigurationManager
    {
        public static IConfiguration Configuration { get; set; }
    }
}
