using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Paradise.Rendering.WebGPU;
using Paradise.WebGPU;

namespace Paradise.Testing;

/// <summary>Counts the native objects Dawn has alive in this process.</summary>
/// <remarks>
/// <para>Nothing but its owner releases a native object, and one left keeps its device, adapter and instance, so a leak
/// grows without an error. macOS alone can tell: its <c>heap</c> tool lists the blocks a process has allocated, and a C++
/// object with virtual functions starts with the address of its class's table, which lies in the library it is from.</para>
/// <para>The tool names C++ classes itself where a library has its symbols. Dawn's has none, and the tool then lists no
/// object at all rather than an unnamed one, so <see cref="AssertNoneLeft"/> first checks that it sees a renderer that
/// is alive.</para>
/// </remarks>
internal static partial class DawnObjects
{
    private const string HeapTool = "/usr/bin/heap";

    /// <summary>Fails where <paramref name="use"/> leaves native objects alive; skips where nothing can count them.</summary>
    /// <param name="use">Creates, uses and disposes; run once before counting, for what a process makes once. False
    /// where it could not run, having skipped the test.</param>
    /// <remarks>For tests marked <c>[NotInParallel]</c>: another test's renderer would be counted.</remarks>
    public static async Task AssertNoneLeft(Func<bool> use)
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists(HeapTool))
        {
            global::TUnit.Core.Skip.Test("Only macOS's heap tool can list the native objects of a process.");
            return;
        }
        if (!use()) return;
        var before = CountAlive();
        int withRenderer;
        using (WebGpuRenderer.CreateHeadless()) withRenderer = CountAlive();
        for (var i = 0; i < 3; i++) use();
        var after = CountAlive();

        await Assert.That(withRenderer).IsGreaterThan(before).Because("a renderer that is alive must be counted");
        await Assert.That(after - before).IsEqualTo(0).Because("every native object must be released");
    }

    private static unsafe int CountAlive()
    {
        var tables = ReadOnlyDataOfDawn();
        var self = TaskSelf();
        var count = 0;
        foreach (Match block in BlockAddress().Matches(ListBlocks()))
        {
            ulong firstWord = 0, read = 0;
            // Through the kernel: the block may have been freed since it was listed.
            var address = ulong.Parse(block.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (ReadMemory(self, address, sizeof(ulong), (ulong)&firstWord, &read) == 0
                && firstWord >= tables.Start && firstWord < tables.End) count++;
        }
        return count;
    }

    private static string ListBlocks()
    {
        using var heap = Process.Start(new ProcessStartInfo(HeapTool, ["--addresses=all", "--noContent", $"{Environment.ProcessId}"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var error = heap.StandardError.ReadToEndAsync();
        var output = heap.StandardOutput.ReadToEnd();
        heap.WaitForExit();
        return heap.ExitCode == 0 ? output : throw new InvalidOperationException($"{HeapTool} failed: {error.GetAwaiter().GetResult()}");
    }

    private static unsafe (ulong Start, ulong End) ReadOnlyDataOfDawn()
    {
        var library = NativeLibrary.Load("webgpu_dawn", typeof(Wgpu).Assembly, null);
        try
        {
            var symbol = stackalloc nint[4];
            if (FindSymbol(NativeLibrary.GetExport(library, "wgpuCreateInstance"), symbol) == 0)
                throw new InvalidOperationException("The Dawn library's image was not found.");
            // Dl_info's second member is the image's header.
            nuint size = 0;
            var start = (ulong)SegmentData(symbol[1], "__DATA_CONST", &size);
            return (start, start + size);
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    [GeneratedRegex(@"^\s*0x([0-9a-f]+): ", RegexOptions.Multiline)]
    private static partial Regex BlockAddress();

    [LibraryImport("libSystem", EntryPoint = "dladdr")]
    private static unsafe partial int FindSymbol(nint address, nint* info);

    [LibraryImport("libSystem", EntryPoint = "getsegmentdata", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial nint SegmentData(nint header, string segment, nuint* size);

    [LibraryImport("libSystem", EntryPoint = "task_self_trap")]
    private static partial uint TaskSelf();

    [LibraryImport("libSystem", EntryPoint = "mach_vm_read_overwrite")]
    private static unsafe partial int ReadMemory(uint task, ulong address, ulong size, ulong destination, ulong* read);
}
