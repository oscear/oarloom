namespace Oarloom.Core.Design;

public enum TypeCategory { Integer, Decimal, Text, Binary, Temporal, Other }

/// <summary>
/// 设计器类型下拉里的一项，同时决定属性面板哪些格子能填（参考 HeidiSQL 的 TDBDatatype）。
/// 类型下拉允许手输，列表里没有的类型（自定义类型、域）也能用，只是按「无长度」处理。
/// </summary>
public sealed record DataTypeSpec(
    string Name,
    TypeCategory Category,
    bool HasLength = false,
    bool HasScale = false,
    string DefaultLength = "",
    bool CanUnsigned = false,
    bool HasCharset = false)
{
    public static DataTypeSpec? Find(IEnumerable<DataTypeSpec> specs, string type) =>
        specs.FirstOrDefault(s => string.Equals(s.Name, type.Trim(), StringComparison.OrdinalIgnoreCase));
}

public static class DataTypeCatalog
{
    private static DataTypeSpec I(string n, bool unsigned = false) => new(n, TypeCategory.Integer, CanUnsigned: unsigned);
    private static DataTypeSpec D(string n, string len = "", bool scale = true, bool unsigned = false) =>
        new(n, TypeCategory.Decimal, HasLength: len != "", HasScale: scale && len != "", DefaultLength: len, CanUnsigned: unsigned);
    private static DataTypeSpec S(string n, string len = "", bool charset = false) =>
        new(n, TypeCategory.Text, HasLength: len != "", DefaultLength: len, HasCharset: charset);
    private static DataTypeSpec B(string n, string len = "") => new(n, TypeCategory.Binary, HasLength: len != "", DefaultLength: len);
    private static DataTypeSpec T(string n, bool precision = false) => new(n, TypeCategory.Temporal, HasLength: precision);
    private static DataTypeSpec O(string n) => new(n, TypeCategory.Other);

    public static readonly IReadOnlyList<DataTypeSpec> MySql = new[]
    {
        I("tinyint", true), I("smallint", true), I("mediumint", true), I("int", true), I("bigint", true),
        D("decimal", "10", unsigned: true), D("float", unsigned: true), D("double", unsigned: true),
        new DataTypeSpec("bit", TypeCategory.Integer, HasLength: true, DefaultLength: "1"),
        S("char", "1", true), S("varchar", "255", true),
        S("tinytext", charset: true), S("text", charset: true), S("mediumtext", charset: true), S("longtext", charset: true),
        new DataTypeSpec("enum", TypeCategory.Text, HasLength: true, HasCharset: true),
        new DataTypeSpec("set", TypeCategory.Text, HasLength: true, HasCharset: true),
        B("binary", "1"), B("varbinary", "255"), B("tinyblob"), B("blob"), B("mediumblob"), B("longblob"),
        T("date"), T("time", true), T("datetime", true), T("timestamp", true), T("year"),
        O("json"), O("geometry"), O("point"), O("linestring"), O("polygon")
    };

    public static readonly IReadOnlyList<DataTypeSpec> PostgreSql = new[]
    {
        I("smallint"), I("integer"), I("bigint"),
        D("numeric", "10"), D("real"), D("double precision"), D("money"),
        O("boolean"),
        S("char", "1"), S("varchar", "255"), S("text"),
        B("bytea"),
        T("date"), T("time", true), T("timetz", true), T("timestamp", true), T("timestamptz", true), T("interval", true),
        O("uuid"), O("json"), O("jsonb"), O("xml"), O("inet"), O("cidr"), O("macaddr"),
        O("point"), O("tsvector"), O("integer[]"), O("text[]")
    };

    public static readonly IReadOnlyList<DataTypeSpec> Dameng = new[]
    {
        I("TINYINT"), I("SMALLINT"), I("INT"), I("BIGINT"), I("BYTE"),
        D("DECIMAL", "22"), D("NUMBER", "22"), D("NUMERIC", "22"), D("FLOAT"), D("DOUBLE"), D("REAL"),
        new DataTypeSpec("BIT", TypeCategory.Integer),
        S("CHAR", "1"), S("VARCHAR", "50"), S("VARCHAR2", "50"), S("NCHAR", "1"), S("NVARCHAR", "50"),
        S("TEXT"), S("CLOB"),
        B("BINARY", "1"), B("VARBINARY", "50"), B("BLOB"), B("IMAGE"),
        T("DATE"), T("TIME", true), T("DATETIME", true), T("TIMESTAMP", true),
        O("BOOLEAN")
    };

    public static readonly IReadOnlyList<DataTypeSpec> Sqlite = new[]
    {
        I("INTEGER"), D("REAL"), D("NUMERIC"), D("DECIMAL", "10"),
        S("TEXT"), S("VARCHAR", "255"), S("CHAR", "1"),
        B("BLOB"),
        T("DATE"), T("DATETIME"),
        O("BOOLEAN")
    };
}
