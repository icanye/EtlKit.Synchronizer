using System.Collections;
using System.Data.Common;
using System.Globalization;
using EtlKit.Synchronizer.Core.Enums;
using EtlKit.Synchronizer.Core.Models;

namespace EtlKit.Synchronizer.Engine.Pipeline;

/// <summary>
/// 将内存定界微批次 <see cref="RowBatch"/> 零拷贝包装为只进流式 <see cref="DbDataReader"/>，
/// 供 <c>SqlBulkCopy.WriteToServerAsync</c> 等原生 ADO.NET 批量导入器直接消费，避免构造高开销的 <c>DataTable</c> 或 <c>ExpandoObject</c>。
/// </summary>
public sealed class BatchDataReaderAdapter : DbDataReader
{
    private readonly RowBatch _batch;
    private readonly Dictionary<string, int> _exactOrdinals;
    private readonly Dictionary<string, int> _ignoreCaseOrdinals;
    private int _rowIndex = -1;
    private bool _isClosed;

    /// <summary>
    /// 使用单个已归一化的 <see cref="RowBatch"/> 初始化 <see cref="BatchDataReaderAdapter"/>。
    /// </summary>
    /// <param name="batch">待流式暴露的数据微批次。</param>
    public BatchDataReaderAdapter(RowBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        _batch = batch;

        // SqlBulkCopy 客户端列映射字典严格区分大小写，因此优先建立精确大小写索引，并辅以大小写无关回退索引
        _exactOrdinals = new Dictionary<string, int>(batch.Columns.Count, StringComparer.Ordinal);
        _ignoreCaseOrdinals = new Dictionary<string, int>(batch.Columns.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < batch.Columns.Count; i++)
        {
            string colName = batch.Columns[i].Name;
            _exactOrdinals.TryAdd(colName, i);
            _ignoreCaseOrdinals.TryAdd(colName, i);
        }
    }

    /// <summary>获取当前微批次中的列数量。</summary>
    public override int FieldCount => _batch.Columns.Count;

    /// <summary>指示当前微批次是否包含至少一行数据。</summary>
    public override bool HasRows => _batch.RowCount > 0;

    /// <summary>获取读取器是否已关闭。</summary>
    public override bool IsClosed => _isClosed;

    /// <summary>获取嵌套深度（平面批次恒为 0）。</summary>
    public override int Depth => 0;

    /// <summary>获取受影响行数（查询读取器恒返回 -1）。</summary>
    public override int RecordsAffected => -1;

    /// <summary>按列序号读取当前行的字段值。</summary>
    /// <param name="ordinal">从 0 开始的列索引。</param>
    public override object this[int ordinal] => GetValue(ordinal);

    /// <summary>按列名读取当前行的字段值。</summary>
    /// <param name="name">列名。</param>
    public override object this[string name] => GetValue(GetOrdinal(name));

    /// <summary>推进游标至下一行。</summary>
    /// <returns>若仍有可用数据行则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public override bool Read()
    {
        ObjectDisposedException.ThrowIf(_isClosed, this);
        int next = _rowIndex + 1;
        if (next >= _batch.RowCount)
        {
            return false;
        }

        _rowIndex = next;
        return true;
    }

    /// <summary>异步推进游标至下一行（纯内存批次无 I/O 阻塞，仅响应取消令牌）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>若仍有可用数据行则返回 <see langword="true"/>。</returns>
    public override Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Read());
    }

    /// <summary>多结果集跳转（单批次仅含单一结果集，恒返回 <see langword="false"/>）。</summary>
    public override bool NextResult() => false;

    /// <summary>异步多结果集跳转（恒返回 <see langword="false"/>）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>关闭当前读取器。</summary>
    public override void Close() => _isClosed = true;

    /// <summary>判断指定列在当前行是否为 SQL <c>NULL</c>。</summary>
    /// <param name="ordinal">从 0 开始的列索引。</param>
    public override bool IsDBNull(int ordinal)
    {
        object? raw = GetRawCell(ordinal);
        return raw is null or DBNull;
    }

    /// <summary>读取指定列在当前行的 ADO.NET 兼容值（空值统一返回 <see cref="DBNull.Value"/>）。</summary>
    /// <param name="ordinal">从 0 开始的列索引。</param>
    public override object GetValue(int ordinal)
    {
        object? raw = GetRawCell(ordinal);
        if (raw is null or DBNull)
        {
            return DBNull.Value;
        }

        // 将 .NET DateOnly / TimeOnly 适配为 SqlBulkCopy 等全版本 ADO.NET 通道原生识别的 DateTime / TimeSpan
        return raw switch
        {
            DateOnly d => d.ToDateTime(TimeOnly.MinValue),
            TimeOnly t => t.ToTimeSpan(),
            _ => raw
        };
    }

    /// <summary>将当前行的全部列值复制到目标数组中。</summary>
    /// <param name="values">接收列值的目标数组。</param>
    /// <returns>实际复制的列数。</returns>
    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    /// <summary>获取指定列的名称。</summary>
    /// <param name="ordinal">从 0 开始的列索引。</param>
    public override string GetName(int ordinal) => _batch.Columns[ordinal].Name;

    /// <summary>根据列名查找从 0 开始的列序号。</summary>
    /// <param name="name">列名。</param>
    public override int GetOrdinal(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (_exactOrdinals.TryGetValue(name, out int ordinal) ||
            _ignoreCaseOrdinals.TryGetValue(name, out ordinal))
        {
            return ordinal;
        }

        throw new IndexOutOfRangeException($"列名 '{name}' 在当前批次中不存在。");
    }

    /// <summary>获取指定列的原生类型名称。</summary>
    /// <param name="ordinal">从 0 开始的列索引。</param>
    public override string GetDataTypeName(int ordinal) => _batch.Columns[ordinal].NativeType;

    /// <summary>获取指定列映射的 CLR 字段类型。</summary>
    /// <param name="ordinal">从 0 开始的列索引。</param>
    public override Type GetFieldType(int ordinal) => _batch.Columns[ordinal].CanonicalType switch
    {
        CanonicalDataType.Boolean => typeof(bool),
        CanonicalDataType.Int16 => typeof(short),
        CanonicalDataType.Int32 => typeof(int),
        CanonicalDataType.Int64 => typeof(long),
        CanonicalDataType.Float => typeof(float),
        CanonicalDataType.Double => typeof(double),
        CanonicalDataType.Decimal or CanonicalDataType.Int128 => typeof(decimal),
        CanonicalDataType.Bytes => typeof(byte[]),
        CanonicalDataType.DateOnly or CanonicalDataType.DateTimeUnspecified => typeof(DateTime),
        CanonicalDataType.DateTimeUtc => typeof(DateTimeOffset),
        CanonicalDataType.TimeOnly => typeof(TimeSpan),
        CanonicalDataType.Guid => typeof(Guid),
        _ => typeof(string)
    };

    /// <summary>读取布尔值。</summary>
    /// <param name="ordinal">列索引。</param>
    public override bool GetBoolean(int ordinal) => Convert.ToBoolean(GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>读取单字节整数。</summary>
    /// <param name="ordinal">列索引。</param>
    public override byte GetByte(int ordinal) => Convert.ToByte(GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>读取二进制字节流片段。</summary>
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        byte[] bytes = (byte[])GetValue(ordinal);
        if (buffer is null)
        {
            return bytes.LongLength;
        }

        int copyCount = (int)Math.Min(length, Math.Max(0, bytes.LongLength - dataOffset));
        Array.Copy(bytes, (int)dataOffset, buffer, bufferOffset, copyCount);
        return copyCount;
    }

    /// <summary>读取单个字符。</summary>
    /// <param name="ordinal">列索引。</param>
    public override char GetChar(int ordinal) => Convert.ToChar(GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>读取字符数组片段。</summary>
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
    {
        string text = GetString(ordinal);
        if (buffer is null)
        {
            return text.Length;
        }

        int copyCount = (int)Math.Min(length, Math.Max(0, text.Length - dataOffset));
        text.CopyTo((int)dataOffset, buffer, bufferOffset, copyCount);
        return copyCount;
    }

    /// <summary>读取 <see cref="DateTime"/> 值。</summary>
    /// <param name="ordinal">列索引。</param>
    public override DateTime GetDateTime(int ordinal) => GetValue(ordinal) switch
    {
        DateTime dt => dt,
        DateTimeOffset dto => dto.UtcDateTime,
        var other => Convert.ToDateTime(other, CultureInfo.InvariantCulture)
    };

    /// <summary>读取 <see cref="decimal"/> 值。</summary>
    /// <param name="ordinal">列索引。</param>
    public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>读取双精度浮点数。</summary>
    /// <param name="ordinal">列索引。</param>
    public override double GetDouble(int ordinal) => Convert.ToDouble(GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>读取单精度浮点数。</summary>
    /// <param name="ordinal">列索引。</param>
    public override float GetFloat(int ordinal) => Convert.ToSingle(GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>读取 <see cref="Guid"/> 值。</summary>
    /// <param name="ordinal">列索引。</param>
    public override Guid GetGuid(int ordinal) => GetValue(ordinal) switch
    {
        Guid g => g,
        string s => Guid.Parse(s),
        byte[] b => new Guid(b),
        var other => throw new InvalidCastException($"无法将类型 '{other.GetType().Name}' 转换为 Guid。")
    };

    /// <summary>读取 16 位有符号整数。</summary>
    /// <param name="ordinal">列索引。</param>
    public override short GetInt16(int ordinal) => Convert.ToInt16(GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>读取 32 位有符号整数。</summary>
    /// <param name="ordinal">列索引。</param>
    public override int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>读取 64 位有符号整数。</summary>
    /// <param name="ordinal">列索引。</param>
    public override long GetInt64(int ordinal) => Convert.ToInt64(GetValue(ordinal), CultureInfo.InvariantCulture);

    /// <summary>读取字符串值。</summary>
    /// <param name="ordinal">列索引。</param>
    public override string GetString(int ordinal) => Convert.ToString(GetValue(ordinal), CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>返回枚举器以支持 <see cref="DbEnumerator"/> 遍历。</summary>
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

    /// <summary>释放读取器资源。</summary>
    /// <param name="disposing">是否释放托管资源。</param>
    protected override void Dispose(bool disposing)
    {
        _isClosed = true;
        base.Dispose(disposing);
    }

    private object? GetRawCell(int ordinal)
    {
        if (_rowIndex < 0 || _rowIndex >= _batch.RowCount)
        {
            throw new InvalidOperationException("游标尚未调用 Read() 定位到有效数据行，或已读取完毕。");
        }

        return _batch.Rows[_rowIndex][ordinal];
    }
}
