using System.Globalization;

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
        IReadOnlyList<double?> perAdapter = TryGetUtilizations();
        double max = 0;
        foreach (double? value in perAdapter)
        {
            if (value is double v && v > max)
            {
                max = v;
            }
        }

        return perAdapter.Count > 0 ? max : null;
    }

    /// <summary>
    /// 每个物理适配器的利用率，按 PDH 实例名的 phys 索引排列；
    /// 该拍无有效实例的卡为 null，计数器不可用时为空列表。
    /// </summary>
    public IReadOnlyList<double?> TryGetUtilizations()
    {
        if (_counter == 0 || _query == 0)
        {
            return [];
        }

        try
        {
            if (PdhApi.CollectQueryData(_query) != 0)
            {
                return [];
            }

            uint size = 0;
            int rc = PdhApi.GetFormattedCounterArray(_counter, PdhFmtDouble, ref size, out uint count, null);
            if (rc != 0 && size == 0)
            {
                return [];
            }

            // 分配上限防御：native 返回异常超大值时直接放弃，避免误分配大内存。
            const uint maxBufferBytes = 16 * 1024 * 1024;
            if (size > maxBufferBytes)
            {
                return [];
            }

            // 多留 16 字节余量，避免个别版本写满时的越界风险。
            byte[] buffer = new byte[size + 16];
            rc = PdhApi.GetFormattedCounterArray(_counter, PdhFmtDouble, ref size, out count, buffer);
            if (rc != 0 || count == 0)
            {
                return [];
            }

            return Parse(buffer, count);
        }
        catch
        {
            return [];
        }
    }

    /// <summary>PDH GPU Engine 实例名中的 luid_0xHHHHHHHH_0xLLLLLLLL，与 DXGI AdapterLuid 对应。</summary>
    private static bool TryParseLuid(string name, out ulong luid)
    {
        luid = 0;
        int pos = name.IndexOf("luid_0x", StringComparison.Ordinal);
        if (pos < 0)
        {
            return false;
        }

        int start = pos + "luid_".Length;
        int separator = name.IndexOf('_', start);
        if (separator < 0
            || !uint.TryParse(name[(start + 2)..separator], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint high))
        {
            return false;
        }

        int lowStart = separator + 3;
        int end = lowStart;
        while (end < name.Length && Uri.IsHexDigit(name[end]))
        {
            end++;
        }

        if (end <= lowStart
            || !uint.TryParse(name[lowStart..end], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint low))
        {
            return false;
        }

        luid = ((ulong)high << 32) | low;
        return true;
    }

    private static double?[] Parse(byte[] buffer, uint count)
    {
        // 同一张显卡每个进程一条记录：按 (luid, 引擎类型) 跨进程求和后，
        // 每张卡取引擎最大值；数组按 DXGI 硬件适配器索引排列。
        IReadOnlyList<(ulong Luid, string Description)> catalog = DxgiApi.GetHardwareAdaptersCached();
        var perAdapterEngine = new Dictionary<(ulong Luid, string Tag), double>();
        var hasData = new Dictionary<ulong, bool>();

        // ==== 解析 PDH 数组 ====
        // 形状校验：条目数与缓冲区长度必须自洽，防止 native 异常返回导致的越界读。
        if (catalog.Count == 0 || count == 0
            || (nuint)count * (nuint)sizeof(PdhApi.PdhFmtCounterValueItem) > (nuint)buffer.Length)
        {
            return [];
        }

        fixed (byte* raw = buffer)
        {
            byte* bufferEnd = raw + buffer.Length;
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

                // 野指针防护：Name 应指向缓冲区内部的实例名字符串，
                // 零指针或越界指针一律丢弃，绝不碰缓冲区以外的内存。
                if (item.Name == nint.Zero || (byte*)item.Name < raw || (byte*)item.Name >= bufferEnd)
                {
                    continue;
                }

                // 有界读取：在缓冲区内查找终止符，未找到则视为无效数据。
                string name = ReadBoundedUnicode((byte*)item.Name, bufferEnd) ?? string.Empty;
                if (!TryParseLuid(name, out ulong luid))
                {
                    continue;
                }

                int typePos = name.IndexOf("engtype_", StringComparison.Ordinal);
                string tag = typePos >= 0 ? name[typePos..] : name;

                // 全零也算有效数据：GPU 空闲应返回 0%，而不是与“计数器缺失”混为一谈。
                hasData[luid] = true;
                if (value <= 0)
                {
                    continue;
                }

                perAdapterEngine[(luid, tag)] = perAdapterEngine.GetValueOrDefault((luid, tag)) + value;
            }
        }

        if (catalog.Count == 0)
        {
            return [];
        }

        double?[] result = new double?[catalog.Count];
        for (int i = 0; i < catalog.Count; i++)
        {
            ulong luid = catalog[i].Luid;
            double sum = 0;
            bool valid = false;
            foreach ((ulong keyLuid, string tag) in perAdapterEngine.Keys)
            {
                if (keyLuid == luid)
                {
                    sum = Math.Max(sum, perAdapterEngine[(keyLuid, tag)]);
                }
            }

            if (hasData.TryGetValue(luid, out bool hasValue) && hasValue)
            {
                valid = true;
            }

            result[i] = valid ? Math.Min(1.0, sum / 100.0) : null;
        }

        return result;
    }

    /// <summary>在 [start, end) 范围内读取以 '\0' 结尾的 UTF-16 字符串；
    /// 终止符缺失或指针未对齐时返回 null，保证不越界。</summary>
    private static unsafe string? ReadBoundedUnicode(byte* start, byte* end)
    {
        if (end - start < sizeof(char) || (nint)start % sizeof(char) != 0)
        {
            return null;
        }

        char* p = (char*)start;
        char* last = (char*)end;
        for (char* q = p; q < last; q++)
        {
            if (*q == '\0')
            {
                return new string(p, 0, (int)(q - p));
            }
        }

        return null;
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
