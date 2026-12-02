using System.Runtime.CompilerServices;
using dnGREP.Common;

namespace Tests
{
    internal static class TestSettingsInitializer
    {
        // GrepSettings.Instance is not safe for concurrent first access, and xunit runs test classes in parallel
        [ModuleInitializer]
        internal static void LoadSettings()
        {
            _ = GrepSettings.Instance;
        }
    }
}
