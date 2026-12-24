using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MappingTheRealm.Navigation;

internal sealed class MeshFileLock : IDisposable
{
    private readonly Mutex mutex;

    internal MeshFileLock(string path, CancellationToken token)
    {
        var key = Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant());
        mutex = new Mutex(false, "MappingTheRealm-" + Convert.ToHexString(SHA256.HashData(key)));
        try
        {
            do { token.ThrowIfCancellationRequested(); } while (!mutex.WaitOne(100));
        }
        catch (AbandonedMutexException) { }
        catch { mutex.Dispose(); throw; }
    }

    public void Dispose()
    {
        mutex.ReleaseMutex();
        mutex.Dispose();
    }
}
