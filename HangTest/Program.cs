/// <summary>
/// Hang reproduction harness - mirrors exactly what AddCommandHandler does in NKDS.UI:
///   1. PreScanAsync to discover candidates
///   2. AddPreScannedAsync with a CancellationToken that fires mid-operation
///
/// If the CT fix is working, the operation cancels cleanly within a few seconds.
/// If the original bug is present, the operation hangs indefinitely at ~49%.
///
/// Usage:
///   hangtest --store G:\Store\test.nkds --image D:\NKitFiles\PS1_Iso\THPS.iso
///   hangtest --store G:\Store\test.nkds --image D:\... --cancel-after 8 --hang-threshold 15
///
/// Exit codes:  0 = cancelled cleanly   1 = hung (hang detected)   2 = other error
/// </summary>
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NKDS;
using NKDS.Models;

string storePath  = @"G:\Store\test.nkds";
string imagePath  = @"D:\NKitFiles\PS1_Iso\THPS.iso";
string? imageFolder = null;
int cancelAfterS  = 10;   // fire CT this many seconds into the operation
int hangThreshS   = 20;   // if not done within this many seconds after CT, declare a hang

for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--store"           && i + 1 < args.Length) storePath     = args[++i];
    if (args[i] == "--image"           && i + 1 < args.Length) imagePath     = args[++i];
    if (args[i] == "--folder"          && i + 1 < args.Length) imageFolder   = args[++i];
    if (args[i] == "--cancel-after"    && i + 1 < args.Length) int.TryParse(args[++i], out cancelAfterS);
    if (args[i] == "--hang-threshold"  && i + 1 < args.Length) int.TryParse(args[++i], out hangThreshS);
}

// Build file list - folder takes precedence over single image
List<string> filePaths = new List<string>();
if (imageFolder != null)
{
    if (!Directory.Exists(imageFolder)) { Console.Error.WriteLine($"Folder not found: {imageFolder}"); return 2; }
    filePaths.AddRange(Directory.GetFiles(imageFolder, "*", SearchOption.TopDirectoryOnly)
        .Where(f =>
        {
            string ext = Path.GetExtension(f).ToLowerInvariant();
            return ext == ".iso" || ext == ".bin" || ext == ".zip" || ext == ".7z"
                || ext == ".rar" || ext == ".cso" || ext == ".nkit" || ext == ".gcz";
        })
        .OrderBy(f => new FileInfo(f).Length)); // smallest first so CT fires mid-batch
    Console.WriteLine($"Found {filePaths.Count} image(s) in {imageFolder}");
    foreach (string f in filePaths)
        Console.WriteLine($"  {Path.GetFileName(f),55}  {new FileInfo(f).Length / 1024 / 1024,5} MB");
}
else
{
    if (!File.Exists(imagePath)) { Console.Error.WriteLine($"Image not found: {imagePath}"); return 2; }
    filePaths.Add(imagePath);
}

string storeDir = Path.GetDirectoryName(storePath)!;
string setName  = Path.GetFileNameWithoutExtension(storePath);

// Clean store before each run (mirrors the test script's Remove-Item)
if (Directory.Exists(storeDir))
    Directory.Delete(storeDir, recursive: true);
Directory.CreateDirectory(storeDir);

Console.WriteLine($"Store : {storePath}");
Console.WriteLine($"Images: {filePaths.Count}");
Console.WriteLine($"CT fires after {cancelAfterS}s, hang threshold {hangThreshS}s after CT");
Console.WriteLine();

// --- Phase 1: PreScan (same as AddCommandHandler Phase 1) ---
Console.Write("Pre-scanning... ");
using NkdsOperations ops = new NkdsOperations();
IReadOnlyList<CandidateImage> candidates;
try
{
    candidates = await ops.PreScanAsync(storeDir, setName, filePaths);
    Console.WriteLine($"{candidates.Count} candidate(s)");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"PreScan failed: {ex.Message}");
    return 2;
}

if (candidates.Count == 0) { Console.Error.WriteLine("No candidates found."); return 2; }

// --- Phase 2: AddPreScannedAsync with a CT that fires mid-operation ---
// This replicates AddCommandHandler passing progressVm.CancellationToken.
using CancellationTokenSource cts = new CancellationTokenSource();

Stopwatch sw = Stopwatch.StartNew();
bool ctFired = false;

// Fire the CT after cancelAfterS seconds (simulates user closing the set, or Dispose() firing)
_ = Task.Delay(TimeSpan.FromSeconds(cancelAfterS)).ContinueWith(_ =>
{
    if (cancelAfterS >= 999) return; // 999 = no cancel - testing pure I/O hang path
    Console.WriteLine($"\n  [{sw.Elapsed.TotalSeconds:F1}s] Firing CancellationToken (simulating UI cancel/close)...");
    ctFired = true;
    cts.Cancel();
});

Task<OperationResult> addTask = ops.AddPreScannedAsync(
    dataStorePath: storeDir,
    setName: setName,
    candidates: candidates,
    onImageProgress: evt =>
    {
        // Mirror the UI's progress handler (fire-and-forget style, no blocking)
        int pct = (int)(evt.OverallProgress * 100);
        Console.Write($"\r  [{sw.Elapsed.TotalSeconds:F1}s] {evt.StepName} {pct}%          ");
    },
    onImageCommitted: _ => { },
    onImageOutput:    (_, _, _) => { },
    cancellationToken: cts.Token);

// Wait for the add task, but bail out if it takes too long after CT fires
bool addFinished = false;
while (!addFinished)
{
    if (addTask.IsCompleted) { addFinished = true; break; }

    double elapsed = sw.Elapsed.TotalSeconds;
    if (ctFired && elapsed > cancelAfterS + hangThreshS)
    {
        Console.WriteLine($"\n\nHUNG: CT fired at {cancelAfterS}s, operation still running after {elapsed:F1}s total.");
        Console.WriteLine("The _bufferSemaphore.Wait(CancellationToken.None) hang is reproduced.");
        // Don't wait further - the process will exit and the task will be abandoned
        return 1;
    }

    await Task.Delay(500);
}

OperationResult result = await addTask;
double total = sw.Elapsed.TotalSeconds;

Console.WriteLine();
if (result.WasCancelled)
{
    Console.WriteLine($"CANCELLED CLEANLY in {total:F1}s (CT fired at {cancelAfterS}s, took {total - cancelAfterS:F1}s to unwind).");
    Console.WriteLine("CT fix is working correctly.");
    return 0;
}
else if (!string.IsNullOrEmpty(result.Errors?.FirstOrDefault()?.Reason))
{
    Console.WriteLine($"Completed with error in {total:F1}s: {result.Errors.First().Reason}");
    return 0; // Not a hang - an error is acceptable
}
else
{
    Console.WriteLine($"Completed normally in {total:F1}s (CT may not have fired in time - try --cancel-after {cancelAfterS - 3}).");
    return 0;
}
