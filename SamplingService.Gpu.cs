using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using MonitorModule.Models;
using MonitorModule.Native;

namespace MonitorModule;
/// <summary>SamplingService 的 GPU 部分：PDH 逐卡利用率、按卡选择与有效卡集合。</summary>
public sealed partial class SamplingService
{
    private readonly PdhGpuProbe _gpuProbe = new();
    private IReadOnlyList<double?> _gpuUsages = [];
    // 曾采到有效值的 GPU 索引，单调累积：单拍空闲无引擎实例不代表该卡降级，不能据此拉黑。
    private readonly HashSet<int> _activeGpuIndices = [];
    private int _gpuActiveRevision;
    public IReadOnlyList<double?> GetGpuUsages()
    {
        lock (_valueGate)
        {
            return _gpuUsages;
        }
    }

    public IReadOnlyList<int> ActiveGpuIndices
    {
        get
        {
            lock (_valueGate)
            {
                // 返回排序快照，避免把可变集合暴露给界面；顺序稳定便于与目录索引对应。
                int[] indices = new int[_activeGpuIndices.Count];
                _activeGpuIndices.CopyTo(indices);
                Array.Sort(indices);
                return indices;
            }
        }
    }

    public int GpuActiveRevision
    {
        get
        {
            lock (_valueGate)
            {
                return _gpuActiveRevision;
            }
        }
    }

    public double? GetMaxGpuUsage()
    {
        lock (_valueGate)
        {
            if (_gpuUsages.Count == 0)
            {
                return null;
            }

            // 全部为 null 表示该拍没有可用数据，必须返回 null 让界面显示 "—"，
            // 不能退化成 0% 把"计数器失效"当成"显卡空闲"。
            double? max = null;
            foreach (double? value in _gpuUsages)
            {
                if (value is double usage && (max is null || usage > max))
                {
                    max = usage;
                }
            }

            return max;
        }
    }

    private void CollectGpu(HashSet<MetricKind> enabled)
    {
        // GPU 每拍都查：节流会让 5 秒周期下的显卡读数滞后 15 秒，与"实时监控"的预期不符。
        if (!enabled.Contains(MetricKind.Gpu))
        {
            return;
        }

        IReadOnlyList<double?> usages = _gpuProbe.TryGetUtilizations();
        if (usages.Count == 0)
        {
            return;
        }

        lock (_valueGate)
        {
            _gpuUsages = usages;
            // 记录曾给出有效值的卡；空拍（全 null）不新增，也不撤销既有记录。
            for (int i = 0; i < usages.Count; i++)
            {
                if (usages[i].HasValue && _activeGpuIndices.Add(i))
                {
                    _gpuActiveRevision++;
                }
            }
        }
    }
}
