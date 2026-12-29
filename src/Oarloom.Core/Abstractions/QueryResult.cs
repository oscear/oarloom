namespace Oarloom.Core.Abstractions;

public sealed record ResultColumn(
    string Name,
    string DbTypeName,
    Type ClrType,
    /// <summary>该列所属的源表，可空。只有能确定单表来源时结果网格才允许直接编辑。</summary>
    string? SourceTable);

/// <summary>
/// 一个结果集的「一批」数据。
///
/// 这里刻意不用 DataTable/DataSet，也刻意不一次性读完所有行：
/// 每行只是一个 object?[]，是 .NET 上表示行最省内存的形式；
/// 一次只装载 FetchSize 行，其余靠 HasMore + 继续翻页取。
/// 传统客户端在大结果集上吃内存吃到几百 MB，根因就是一次性全量物化，
/// 本项目从数据结构层面堵死这条路。
/// </summary>
public sealed class ResultSet
{
    public required IReadOnlyList<ResultColumn> Columns { get; init; }
    public required List<object?[]> Rows { get; init; }

    /// <summary>服务端还有更多行没取。网格底部据此显示「加载更多」。</summary>
    public bool HasMore { get; set; }

    /// <summary>DML 语句的影响行数；SELECT 为 -1。</summary>
    public int AffectedRows { get; init; } = -1;

    /// <summary>产生该结果集的原始语句，多语句执行时用来标注标签页。</summary>
    public string Sql { get; init; } = "";

    public TimeSpan Elapsed { get; set; }
}

/// <summary>一次「执行」的整体产出：可能有多个结果集（多语句），也可能只有影响行数或报错。</summary>
public sealed class ExecutionOutcome
{
    public List<ResultSet> ResultSets { get; } = new();
    public List<string> Messages { get; } = new();
    public string? Error { get; set; }
    public TimeSpan TotalElapsed { get; set; }
    public bool Success => Error is null;
}
