using System.Runtime.InteropServices;

namespace MonitorModule.Native;

/// <summary>读取任务管理器口径的 GPU 利用率；初始化失败时静默降级。</summary>
internal sealed unsafe class PdhGpuProbe : IDisposable
{
    private const uint PdhFmtDouble = 0x200;
    private const string CounterPath = @"\GPU Engine(*)\Utilization Percentage";

    private nint _query;
    private nint _counter;

    public PdhGpuProbe()
    {
        try
        {
            if (PdhApi.OpenQuery(null, 0, out _query) != 0)
            {
                _query = 0;
                return;
            }

            if (PdhApi.AddEnglishCounter(_query, CounterPath, 0, out _counter) != 0)
            {
                // 这是失败后的清理路径，关闭查询的返回码不影响后续降级逻辑。
                _ = PdhApi.CloseQuery(_query);
                _query = 0;
                _counter = 0;
                return;
            }

            // 部分计数器需要两次采样才有值，初始化时先采一次基准；
            // 基准采样失败会在后续 tick 重试，因此这里显式忽略返回码。
            _ = PdhApi.CollectQueryData(_query);
        }
        catch
        {
            DisposeCore();
        }
    }

    public double? TryGetUtilization()
    {
        if (_counter == 0)
        {
            return null;
        }

        try
        {
            if (PdhApi.CollectQueryData(_query) != 0)
            {
                return null;
            }

            uint size = 0;
            int rc = PdhApi.GetFormattedCounterArray(_counter, PdhFmtDouble, ref size, out uint count, null);
            if (rc != 0 && size == 0)
            {
                return null;
            }

            // 多留 16 字节余量，避免个别版本写满时的越界风险。
            byte[] buffer = new byte[size + 16];
            rc = PdhApi.GetFormattedCounterArray(_counter, PdhFmtDouble, ref size, out count, buffer);
            if (rc != 0 || count == 0)
            {
                return null;
            }

            return Parse(buffer, count);
        }
        catch
        {
            return null;
        }
    }

    private static double? Parse(byte[] buffer, uint count)
    {
        var perEngine = new Dictionary<string, double>(StringComparer.Ordinal);
        int valid = 0;

        // ==== 解析 PDH 数组 ====
        // 同一张显卡每个进程一条记录，按引擎类型跨进程求和后取最大值。
        fixed (byte* raw = buffer)
        {
            PdhApi.PdhFmtCounterValueItem* items = (PdhApi.PdhFmtCounterValueItem*)raw;
            for (int i = 0; i < count; i++)
            {
                PdhApi.PdhFmtCounterValueItem item = items[i];
                if (item.Value.CStatus != 0)
                {
                    continue;
                }

                double value = item.Value.DoubleValue;
                if (double.IsNaN(value))
                {
                    continue;
                }

                // 全零也算有效数据：GPU 空闲应返回 0%，而不是与“计数器缺失”混为一谈。
                valid++;
                if (value <= 0)
                {
                    continue;
                }

                string name = Marshal.PtrToStringUni(item.Name) ?? string.Empty;
                int pos = name.IndexOf("engtype_", StringComparison.Ordinal);
                string tag = pos >= 0 ? name[pos..] : name;
                perEngine[tag] = perEngine.GetValueOrDefault(tag) + value;
            }
        }

        if (valid == 0)
        {
            return null;
        }

        double max = perEngine.Count > 0 ? perEngine.Values.Max() : 0;
        return Math.Min(1.0, max / 100.0);
    }

    private void DisposeCore()
    {
        if (_counter != 0)
        {
            _counter = 0;
        }

        if (_query != 0)
        {
            try
            {
                // 退出清理路径：查询关闭失败也不改变生命周期结束的结果。
                _ = PdhApi.CloseQuery(_query);
            }
            catch
            {
                // 退出路径不向外抛异常。
            }

            _query = 0;
        }
    }

    public void Dispose() => DisposeCore();
}
