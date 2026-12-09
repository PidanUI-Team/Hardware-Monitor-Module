using System.Globalization;

namespace MonitorModule.Native;

/// <summary>读取任务管理器口径的 GPU 利用率；初始化失败时静默降级。</summary>
internal sealed unsafe class PdhGpuProbe : IDisposable
{
    private const uint PdhFmtDouble = 0x200;
    private const string CounterPath = @"\GPU Engine(*)\Utilization Percentage";

    // native 返回异常超大值时直接放弃，避免误分配大内存。
    private const uint MaxBufferBytes = 16 * 1024 * 1024;

    // (适配器, 引擎类型) 聚合表的定长容量：常见机器 8 卡 × 8 引擎以内；溢出时多余条目丢弃。
    private const int MaxEngineBuckets = 96;

    private nint _query;
    private nint _counter;

    // 复用的格式化缓冲：采样由采集门串行化，同一时刻只有一条线程在用，无需每拍重新分配。
    private byte[] _buffer = [];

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

            if (size > MaxBufferBytes)
            {
                return [];
            }

            // 多留 16 字节余量，避免个别版本写满时的越界风险。
            int required = (int)size + 16;
            if (_buffer.Length < required)
            {
                _buffer = new byte[required];
            }

            rc = PdhApi.GetFormattedCounterArray(_counter, PdhFmtDouble, ref size, out count, _buffer);
            if (rc != 0 || count == 0)
            {
                return [];
            }

            // 成功时 PDH 会把 size 回写为实际用量；用它当解析上限，避免读到上一拍的残留字节。
            int used = (int)Math.Min(size, (uint)_buffer.Length);
            return Parse(_buffer, used, count);
        }
        catch
        {
            return [];
        }
    }

    /// <summary>PDH GPU Engine 实例名中的 luid_0xHHHHHHHH_0xLLLLLLLL，与 DXGI AdapterLuid 对应。</summary>
    private static bool TryParseLuid(ReadOnlySpan<char> name, out ulong luid)
    {
        luid = 0;
        int pos = name.IndexOf("luid_0x".AsSpan(), StringComparison.Ordinal);
        if (pos < 0)
        {
            return false;
        }

        int start = pos + "luid_".Length;
        if (start >= name.Length)
        {
            return false;
        }

        int separator = name[start..].IndexOf('_');
        if (separator < 0)
        {
            return false;
        }

        separator += start;
        if (separator <= start + 2)
        {
            return false;
        }

        if (!uint.TryParse(name[(start + 2)..separator], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint high))
        {
            return false;
        }

        int lowStart = separator + 3;
        if (lowStart >= name.Length)
        {
            return false;
        }

        int end = lowStart;
        while (end < name.Length && Uri.IsHexDigit(name[end]))
        {
            end++;
        }

        if (end == lowStart
            || !uint.TryParse(name[lowStart..end], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint low))
        {
            return false;
        }

        luid = ((ulong)high << 32) | low;
        return true;
    }

    /// <summary>把实例名里的 engtype_xxx 归一成稳定的整数键，避免为每个实例分配字符串。</summary>
    private static int ParseEngineType(ReadOnlySpan<char> name)
    {
        int pos = name.IndexOf("engtype_".AsSpan(), StringComparison.Ordinal);
        if (pos < 0)
        {
            return 0;
        }

        ReadOnlySpan<char> type = name[(pos + "engtype_".Length)..];
        if (type.StartsWith("3D", StringComparison.Ordinal))
        {
            return 1;
        }

        if (type.StartsWith("Copy", StringComparison.Ordinal))
        {
            return 2;
        }

        if (type.StartsWith("VideoDecode", StringComparison.Ordinal))
        {
            return 3;
        }

        if (type.StartsWith("VideoEncode", StringComparison.Ordinal))
        {
            return 4;
        }

        if (type.StartsWith("VideoProcessing", StringComparison.Ordinal))
        {
            return 5;
        }

        if (type.StartsWith("VideoScaling", StringComparison.Ordinal))
        {
            return 6;
        }

        if (type.StartsWith("Security", StringComparison.Ordinal))
        {
            return 7;
        }

        // 未知引擎类型按名称哈希落桶：同一类型必然落同一桶，只有少见的自定义驱动才可能共桶。
        return 0x100 | (string.GetHashCode(type) & 0x0F);
    }

    private static int IndexOfAdapter(IReadOnlyList<(ulong Luid, string Description)> catalog, ulong luid)
    {
        for (int i = 0; i < catalog.Count; i++)
        {
            if (catalog[i].Luid == luid)
            {
                return i;
            }
        }

        return -1;
    }

    private double?[] Parse(byte[] buffer, int length, uint count)
    {
        // 同一张显卡每个进程一条记录：按 (luid, 引擎类型) 跨进程求和后，
        // 每张卡取引擎最大值；数组按 DXGI 硬件适配器索引排列。
        IReadOnlyList<(ulong Luid, string Description)> catalog = DxgiApi.GetHardwareAdaptersCached();

        // ==== 解析 PDH 数组 ====
        // 形状校验：条目数与缓冲区长度必须自洽，防止 native 异常返回导致的越界读。
        if (catalog.Count == 0 || count == 0 || length <= 0
            || (long)count * sizeof(PdhApi.PdhFmtCounterValueItem) > length)
        {
            return [];
        }

        int adapterCount = catalog.Count;

        // 三块临时表都放在栈上：卡数与引擎类型数是小常量，不需要每拍在堆上建字典。
        Span<double> best = stackalloc double[adapterCount];
        Span<bool> hasData = stackalloc bool[adapterCount];
        Span<EngineBucket> buckets = stackalloc EngineBucket[MaxEngineBuckets];
        int bucketCount = 0;

        fixed (byte* raw = buffer)
        {
            byte* bufferEnd = raw + length;
            PdhApi.PdhFmtCounterValueItem* items = (PdhApi.PdhFmtCounterValueItem*)raw;
            for (int i = 0; i < (int)count; i++)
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

                // 有界读取实例名：直接在缓冲区上切片，不再为每个实例复制一个字符串。
                ReadOnlySpan<char> name = ReadBoundedUnicode((byte*)item.Name, bufferEnd);
                if (name.IsEmpty || !TryParseLuid(name, out ulong luid))
                {
                    continue;
                }

                int adapter = IndexOfAdapter(catalog, luid);
                if (adapter < 0)
                {
                    continue;
                }

                // 全零也算有效数据：GPU 空闲应返回 0%，而不是与"计数器缺失"混为一谈。
                hasData[adapter] = true;
                if (value <= 0)
                {
                    continue;
                }

                int engineType = ParseEngineType(name);
                bool merged = false;
                for (int b = 0; b < bucketCount; b++)
                {
                    if (buckets[b].Luid == luid && buckets[b].EngineType == engineType)
                    {
                        buckets[b].Sum += value;
                        merged = true;
                        break;
                    }
                }

                if (!merged && bucketCount < MaxEngineBuckets)
                {
                    buckets[bucketCount++] = new EngineBucket { Luid = luid, EngineType = engineType, Sum = value };
                }
            }
        }

        for (int i = 0; i < bucketCount; i++)
        {
            int adapter = IndexOfAdapter(catalog, buckets[i].Luid);
            if (adapter >= 0 && buckets[i].Sum > best[adapter])
            {
                best[adapter] = buckets[i].Sum;
            }
        }

        double?[] result = new double?[adapterCount];
        for (int i = 0; i < adapterCount; i++)
        {
            result[i] = hasData[i] ? Math.Min(1.0, best[i] / 100.0) : null;
        }

        return result;
    }

    /// <summary>在 [start, end) 范围内读取以 '\0' 结尾的 UTF-16 字符串；
    /// 返回的 span 直接指向 PDH 缓冲区，只在本次解析内有效。</summary>
    private static ReadOnlySpan<char> ReadBoundedUnicode(byte* start, byte* end)
    {
        if (end - start < sizeof(char) || (nint)start % sizeof(char) != 0)
        {
            return default;
        }

        char* p = (char*)start;
        char* last = (char*)end;
        for (char* q = p; q < last; q++)
        {
            if (*q == '\0')
            {
                return new ReadOnlySpan<char>(p, (int)(q - p));
            }
        }

        return default;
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

    /// <summary>(适配器 LUID, 引擎类型) 的跨进程累加项，值类型以便放在栈上。</summary>
    private struct EngineBucket
    {
        public ulong Luid;
        public int EngineType;
        public double Sum;
    }
}