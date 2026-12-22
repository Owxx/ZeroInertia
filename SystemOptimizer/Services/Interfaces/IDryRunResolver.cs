using System.Collections.Generic;

namespace SystemOptimizer.Services.Interfaces
{
    public interface IDryRunResolver
    {
        IEnumerable<string> GetModifiedRegistryKeys();
        IEnumerable<string> GetModifiedServices();
        IEnumerable<string> GetModifiedFiles();
        IEnumerable<string> GetExecutedCommands();
    }
}
