using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace StreamSift;

internal static class ReceiverCodec
{
    [ModuleInitializer]
    internal static void Register()
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            if (name.Name != "Concentus") return null;
            using var resource = typeof(ReceiverCodec).Assembly.GetManifestResourceStream("StreamSift.Concentus.dll");
            return resource == null ? null : context.LoadFromStream(resource);
        };
    }
}
