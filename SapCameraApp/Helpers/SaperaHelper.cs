using System;
using System.Collections.Generic;
using DALSA.SaperaLT.SapClassBasic;
using SapCameraApp.Models;

namespace SapCameraApp.Helpers;

/// <summary>
/// Static utilities wrapping Sapera LT static surface — status capture,
/// server enumeration, reverse-dependency disposal. NEVER guess Sapera API:
/// every method here only calls symbols verified against the reflected
/// SaperaApi.md surface.
/// </summary>
public static class SaperaHelper
{
    /// <summary>
    /// Wraps a Sapera boolean-returning call. On false, throws SaperaException
    /// with LastStatusMessage + LastStatusCode captured at the moment of failure.
    /// </summary>
    public static void Check(string operation, bool result)
    {
        if (!result)
        {
            var msg = SapManager.LastStatusMessage ?? "(no message)";
            var code = SapManager.LastStatusCode;
            throw new SaperaException(operation, code, msg);
        }
    }

    /// <summary>
    /// Non-throwing variant — returns (ok, message, code). Use when failure is
    /// expected/recoverable (e.g., probing whether a resource exists).
    /// </summary>
    public static (bool Ok, string Message, SapStatus Code) Try(bool result)
    {
        if (result) return (true, string.Empty, SapStatus.OK);
        return (false, SapManager.LastStatusMessage ?? "(no message)", SapManager.LastStatusCode);
    }

    /// <summary>
    /// Reads Sapera install/library version.
    /// </summary>
    public static string GetVersionString()
    {
        try
        {
            var v = SapManager.VersionInfo;
            return $"{v.Major}.{v.Minor}.{v.Revision}.{v.Build}";
        }
        catch (Exception ex)
        {
            return $"(unavailable: {ex.Message})";
        }
    }

    /// <summary>
    /// Enumerate every server and its resource counts. Skips the system pseudo-server at index 0.
    /// Returns a snapshot suitable for logging and for picking a target server.
    /// </summary>
    public static IReadOnlyList<SaperaServerInfo> EnumerateServers()
    {
        var list = new List<SaperaServerInfo>();
        int count = SapManager.GetServerCount();
        for (int i = 0; i < count; i++)
        {
            string name;
            try { name = SapManager.GetServerName(i) ?? string.Empty; }
            catch { name = string.Empty; }

            // Server index 0 is the System pseudo-server — exclude from selectable list,
            // but include here so log shows the full count.
            int acq = 0, acqDev = 0;
            try { acq = SapManager.GetResourceCount(i, SapManager.ResourceType.Acq); } catch { }
            try { acqDev = SapManager.GetResourceCount(i, SapManager.ResourceType.AcqDevice); } catch { }

            SapManager.Server serverType;
            try { serverType = SapManager.GetServerType(i); } catch { serverType = SapManager.Server.None; }

            list.Add(new SaperaServerInfo(i, name, serverType, acq, acqDev));
        }
        return list;
    }

    /// <summary>
    /// Pick the frame-grabber server: any non-System server that has at least one Acq resource.
    /// For Camera Link the GenICam camera is a SEPARATE server (CameraLink_N) — see PickAcqDeviceServer.
    /// </summary>
    public static SaperaServerInfo? PickAcquisitionServer(IReadOnlyList<SaperaServerInfo> servers)
    {
        foreach (var s in servers)
        {
            if (s.ServerIndex == 0) continue; // skip System
            if (s.AcqCount > 0) return s;
        }
        return null;
    }

    /// <summary>
    /// Pick the camera server (for GenICam features) — any non-System server with at least one AcqDevice resource.
    /// For Xtium2-CL + GenCP-capable cameras, this is the CameraLink_N server, distinct from the grabber server.
    /// Returns null if the camera does not expose GenICam (legacy CL cameras with serial-port-only control).
    /// </summary>
    public static SaperaServerInfo? PickAcqDeviceServer(IReadOnlyList<SaperaServerInfo> servers)
    {
        foreach (var s in servers)
        {
            if (s.ServerIndex == 0) continue; // skip System
            if (s.AcqDeviceCount > 0) return s;
        }
        return null;
    }

    /// <summary>
    /// Reverse-dependency disposal of a Sapera object. Null-safe. Catches and
    /// returns any exception so the caller can log without exploding.
    /// </summary>
    public static Exception? SafeDestroy(string label, dynamic? obj)
    {
        if (obj == null) return null;
        try
        {
            // All Sapera classes (SapAcquisition, SapAcqDevice, SapBuffer, SapView, SapFlatField,
            // SapTransfer, SapLut, SapFeature) expose Destroy() and Dispose().
            try { obj.Destroy(); } catch { /* Destroy may fail if never created; Dispose still needed */ }
            obj.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            return new InvalidOperationException($"Failed to destroy/dispose {label}: {ex.Message}", ex);
        }
    }
}
