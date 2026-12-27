using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Whisper.net.LibraryLoader;

namespace SkydiveWin.Services;

/// <summary>
/// Finds the ggml Vulkan device index of the GPU that model selection was based on. ggml lists integrated and
/// discrete GPUs together in driver order, so on a hybrid laptop index 0 can be the integrated GPU.
/// </summary>
public static class VulkanDeviceSelector
{
    private const int DescriptionBufferSize = 256;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetRegistryDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetDeviceCountDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void GetDeviceDescriptionDelegate(int device, byte[] description, nuint descriptionSize);

    /// <summary>
    /// Returns the index to pass as WhisperFactoryOptions.GpuDevice. Only the Vulkan backend needs a lookup: CUDA lists
    /// NVIDIA devices only, and a Vulkan index could be out of range there, which would silently disable the GPU.
    /// </summary>
    public static (int Index, string? DeviceName) Resolve(IReadOnlyList<RuntimeLibrary> runtimeOrder, string? gpuName)
    {
        if (runtimeOrder.Count == 0 || runtimeOrder[0] != RuntimeLibrary.Vulkan)
        {
            return (0, null);
        }

        IReadOnlyList<string> devices = ListDevices(
            Path.Combine(AppContext.BaseDirectory, "runtimes", "vulkan", "win-x64", "ggml-vulkan-whisper.dll"));
        int index = SelectIndex(devices, gpuName);
        return (index, index < devices.Count ? devices[index] : null);
    }

    /// <summary>
    /// Picks the device whose name matches <paramref name="gpuName"/>: exact match first, then partial match, then the
    /// only NVIDIA device when an NVIDIA GPU was detected. Falls back to 0, the backend's default.
    /// </summary>
    public static int SelectIndex(IReadOnlyList<string> deviceNames, string? gpuName)
    {
        string target = Normalize(gpuName);
        if (target.Length == 0)
        {
            return 0;
        }

        string[] names = deviceNames.Select(Normalize).ToArray();

        int exact = Array.FindIndex(names, n => n == target);
        if (exact >= 0)
        {
            return exact;
        }

        int partial = Array.FindIndex(names, n => n.Length > 0 && (n.Contains(target) || target.Contains(n)));
        if (partial >= 0)
        {
            return partial;
        }

        if (target.Contains("nvidia") && names.Count(n => n.Contains("nvidia")) == 1)
        {
            return Array.FindIndex(names, n => n.Contains("nvidia"));
        }

        return 0;
    }

    /// <summary>Lists device names in ggml's own order, or an empty list when the backend cannot be queried.</summary>
    public static IReadOnlyList<string> ListDevices(string backendPath)
    {
        // The library stays loaded on purpose: Whisper.net loads the same file next.
        if (!File.Exists(backendPath) || !NativeLibrary.TryLoad(backendPath, out IntPtr library))
        {
            return [];
        }

        if (!NativeLibrary.TryGetExport(library, "ggml_backend_vk_reg", out IntPtr registryPtr)
            || !NativeLibrary.TryGetExport(library, "ggml_backend_vk_get_device_count", out IntPtr countPtr)
            || !NativeLibrary.TryGetExport(library, "ggml_backend_vk_get_device_description", out IntPtr descriptionPtr))
        {
            return [];
        }

        // Initializes Vulkan and returns null if that fails. Calling the count first would let the native exception escape.
        if (Marshal.GetDelegateForFunctionPointer<GetRegistryDelegate>(registryPtr)() == IntPtr.Zero)
        {
            return [];
        }

        var getCount = Marshal.GetDelegateForFunctionPointer<GetDeviceCountDelegate>(countPtr);
        var getDescription = Marshal.GetDelegateForFunctionPointer<GetDeviceDescriptionDelegate>(descriptionPtr);

        int count = getCount();
        var names = new List<string>(Math.Max(0, count));
        for (int i = 0; i < count; i++)
        {
            byte[] buffer = new byte[DescriptionBufferSize];
            getDescription(i, buffer, (nuint)buffer.Length);
            int length = Array.IndexOf(buffer, (byte)0);
            names.Add(Encoding.UTF8.GetString(buffer, 0, length < 0 ? buffer.Length : length));
        }

        return names;
    }

    private static string Normalize(string? name) =>
        string.Join(' ', (name ?? string.Empty)
            .ToLowerInvariant()
            .Replace("(tm)", " ")
            .Replace("(r)", " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
