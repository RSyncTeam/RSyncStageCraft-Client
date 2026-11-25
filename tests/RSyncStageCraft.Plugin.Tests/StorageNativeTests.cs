using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using RSyncStageCraft.Adapters;
using RSyncStageCraft.Core.Actors.Humans;

namespace RSyncStageCraft.Tests;

/// <summary>S2: the plugin's storage native calls, on the CI runner's own NTFS volume.</summary>
public sealed class StorageNativeTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "rsc-s2-native-" + Guid.NewGuid().ToString("N"));

    public StorageNativeTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void TheProcessQueryIsPresentForThisProcessAndAbsentOnlyForAnIdWithNoProcess()
    {
        Assert.Equal(ProcessPresence.Present, StorageNative.QueryProcess(Environment.ProcessId));
        // An id far above the Windows process-id range: deterministic, with no child process.
        Assert.True(StorageNative.RawAbsent(0x7FFFFFFC));
        Assert.Equal(ProcessPresence.Absent, StorageNative.QueryProcess(0x7FFFFFFC));
        // 0 (the idle process) also fails with ERROR_INVALID_PARAMETER: an id of 0 or below is Unknown and never queried.
        Assert.Equal(ProcessPresence.Unknown, StorageNative.QueryProcess(0));
        Assert.Equal(ProcessPresence.Unknown, StorageNative.QueryProcess(-4));
    }

    [Fact]
    public void AnExitedProcessWhoseObjectIsStillHeldIsPresent()
    {
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0") { UseShellExecute = false, CreateNoWindow = true })!;
        // The Process object keeps its handle, so the exited process object still exists.
        _ = child.Handle;
        child.WaitForExit();
        Assert.Equal(ProcessPresence.Present, StorageNative.QueryProcess(child.Id));
    }

    [Fact]
    public void TheGuardedDeleteRemovesOnlyTheBytesItWasGiven()
    {
        var file = Path.Combine(folder, HumanCatalogueJournal.FileName);
        File.WriteAllBytes(file, [1, 2, 3]);
        Assert.False(StorageNative.DeleteIfUnchanged(file, [1, 2, 4]));
        Assert.False(StorageNative.DeleteIfUnchanged(file, [1, 2]));
        Assert.False(StorageNative.DeleteIfUnchanged(file, [1, 2, 3, 4]));
        Assert.True(File.Exists(file));
        // Open elsewhere for writing: the delete's open shares nothing and fails.
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Assert.False(StorageNative.DeleteIfUnchanged(file, [1, 2, 3]));
        Assert.True(File.Exists(file));
        Assert.True(StorageNative.DeleteIfUnchanged(file, [1, 2, 3]));
        Assert.False(File.Exists(file));
        Assert.False(StorageNative.DeleteIfUnchanged(file, [1, 2, 3]));
        // A folder is never deleted.
        Assert.False(StorageNative.DeleteIfUnchanged(folder, []));
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void ThePluginsStoragePInvokesAreDeclaredOnlyInTheNativeClass()
    {
        // S2: the pinned list. ProtectedAccessKeyStore's crypt32/kernel32 calls predate S2 and are listed too.
        Type[] types;
        try
        {
            types = typeof(StorageNative).Assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            types = exception.Types.OfType<Type>().ToArray();
        }
        var declared = types
            .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(method => method.GetCustomAttribute<DllImportAttribute>() is not null)
                .Select(method => (Type: type.FullName!, method.Name, method.GetCustomAttribute<DllImportAttribute>()!.Value)))
            .Distinct()
            .OrderBy(entry => entry.Type, StringComparer.Ordinal)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
        const string native = "RSyncStageCraft.Adapters.StorageNative";
        const string keys = "RSyncStageCraft.Adapters.ProtectedAccessKeyStore";
        Assert.Equal(
            new[]
            {
                (keys, "CryptProtectData", "crypt32.dll"),
                (keys, "CryptUnprotectData", "crypt32.dll"),
                (keys, "LocalFree", "kernel32.dll"),
                (native, "CloseHandle", "kernel32.dll"),
                (native, "CreateFileW", "kernel32.dll"),
                (native, "DeviceIoControl", "kernel32.dll"),
                (native, "GetCompressedFileSizeW", "kernel32.dll"),
                (native, "GetDiskFreeSpaceW", "kernel32.dll"),
                (native, "GetFileInformationByHandleEx", "kernel32.dll"),
                (native, "GetVolumeInformationW", "kernel32.dll"),
                (native, "OpenProcess", "kernel32.dll"),
                (native, "SetFileInformationByHandle", "kernel32.dll"),
            },
            declared);
        Assert.All(typeof(StorageNative).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Select(method => method.GetCustomAttribute<DllImportAttribute>()).OfType<DllImportAttribute>(),
            import => Assert.True(import.SetLastError));
        // No WOF function anywhere.
        Assert.DoesNotContain(declared, entry => entry.Name.Contains("Wof", StringComparison.OrdinalIgnoreCase) || entry.Value.Contains("wof", StringComparison.OrdinalIgnoreCase));
    }
}
