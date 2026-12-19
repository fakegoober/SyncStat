using System;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace SyncStat;

/// <summary>
/// The game's real GPU memory as the D3D11 driver reports it: here DXVK, which answers
/// IDXGIAdapter3::QueryVideoMemoryInfo from its own Vulkan allocations and the Vulkan
/// memory budget. Local = VRAM; non-local = spilled into system RAM (the stutter zone).
/// Read-only: only queries the adapter, never changes the reservation.
/// </summary>
public sealed unsafe class GpuMemory : IDisposable
{
    public sealed record Reading(ulong LocalUsed, ulong LocalBudget, ulong NonLocalUsed);

    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IidDxgiAdapter3 = new("645967a4-1392-4310-a798-8053ce3e93fd");

    private IDXGIAdapter3* adapter;
    public string? Error { get; private set; }

    public GpuMemory(nint d3d11Device)
    {
        if (d3d11Device == 0) { Error = "no D3D11 device"; return; }
        IDXGIDevice* dxgiDevice = null;
        IDXGIAdapter* baseAdapter = null;
        try
        {
            var iid = IidDxgiDevice;
            var hr = ((ID3D11Device*)d3d11Device)->QueryInterface(&iid, (void**)&dxgiDevice);
            if (hr.FAILED) { Error = $"QueryInterface(IDXGIDevice) 0x{hr.Value:X8}"; return; }
            hr = dxgiDevice->GetAdapter(&baseAdapter);
            if (hr.FAILED) { Error = $"GetAdapter 0x{hr.Value:X8}"; return; }
            iid = IidDxgiAdapter3;
            IDXGIAdapter3* a3 = null;
            hr = baseAdapter->QueryInterface(&iid, (void**)&a3);
            if (hr.FAILED) { Error = $"QueryInterface(IDXGIAdapter3) 0x{hr.Value:X8}"; return; }
            adapter = a3;
        }
        finally
        {
            if (baseAdapter != null) baseAdapter->Release();
            if (dxgiDevice != null) dxgiDevice->Release();
        }
    }

    public Reading? Read()
    {
        if (adapter == null) return null;
        DXGI_QUERY_VIDEO_MEMORY_INFO local, nonLocal;
        var hr = adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP.DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &local);
        if (hr.FAILED) { Error = $"QueryVideoMemoryInfo 0x{hr.Value:X8}"; return null; }
        hr = adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP.DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &nonLocal);
        return new Reading(local.CurrentUsage, local.Budget, hr.FAILED ? 0 : nonLocal.CurrentUsage);
    }

    public void Dispose()
    {
        if (adapter != null)
        {
            adapter->Release();
            adapter = null;
        }
    }
}
