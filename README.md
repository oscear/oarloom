# Oarloom

一个用 C#、.NET 10 和 Avalonia 编写的桌面数据库客户端。可以从一个本地 SQLite 文件开始，浏览表结构，执行 SQL，编辑记录，或者把筛选后的结果导出为 CSV、JSON 等格式。

![Oarloom 中的 SQLite 查询与结果，演示数据由测试程序生成](docs/query.png)

## 从空库开始

安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，然后运行以下命令。首次还原依赖需要访问 NuGet。

```bash
git clone https://github.com/oscear/oarloom.git
cd oarloom
dotnet build Oarloom.sln -c Release
dotnet run --project src/Oarloom.App -c Release
```

1. 点击左上角「＋ 连接」，选择 SQLite。用「新建」创建一个空库，或用「浏览」打开已有文件。路径写错时应用会提示文件不存在。
2. 双击连接，展开 `main`，点「＋ SQL 查询」。在刚建的空库中运行下面的 SQL。
3. 刷新对象列表并打开 `dup_rows`。尝试将某一条 `x` 改为 `z` 并应用。两条记录完全相同，程序会回滚这次写入。放弃编辑后，将唯一的 `y` 改为 `w` 可以成功。

```sql
CREATE TABLE dup_rows (a INTEGER, b VARCHAR(10));
INSERT INTO dup_rows VALUES (1, 'x'), (1, 'x'), (2, 'y');
SELECT a, b, COUNT(*) AS copies FROM dup_rows GROUP BY a, b ORDER BY a;
```

![表格写入匹配两行时的回滚提示](docs/duplicate.png)

## 支持范围

| 数据源 | 当前实现与验证范围 |
| --- | --- |
| SQLite | 本地文件、结构设计、查询、编辑、筛选和导出。自动化测试使用临时库。 |
| MySQL、PostgreSQL、达梦 DM8 | 提供适配器。本版验证了驱动实例化，未连接实际服务器进行完整回归。 |
| Redis | 用 SCAN 分批浏览键，支持字符串、哈希、列表、集合和有序集合，另有命令终端。测试使用本地 Garnet。 |
| KingbaseES | 可选适配器。默认不还原、不分发 Kdbndp。使用者需自行取得授权，把可信的兼容版 `Kdbndp.dll` 放入应用程序目录后重启。本版仅验证了缺少驱动时的提示。 |

数据库名称用于说明兼容性。不同数据库的类型、DDL 和事务能力存在差别。请先在测试库验证变更，重要数据应有可恢复的备份。

## 使用边界

- 查询编辑器默认每个结果集保留至多 1,000 行，多读一次判断是否还有数据。该限制不约束数据库实际执行的工作量、单行大小或所有结果集的总内存。
- 表格更新和删除优先用主键定位，其次使用非空唯一索引，最后尝试可比较的原始字段。每条更新或删除必须恰好影响一行。手动事务需要驱动支持保存点。这个检查不覆盖直接执行的 SQL，也不能阻止所有并发覆盖。
- 连接密码默认仅用于当前会话。勾选保存时，Windows 使用当前用户的 DPAPI，其他平台使用本地密钥文件。密钥与配置同目录，请保护整个目录。主机名、账号、库名、文件路径以及主动保存的查询仍可能以明文存放。
- 应用在系统用户配置目录的 `Oarloom` 子目录保存设置，支持用 `OARLOOM_CONFIG_DIR` 指定独立目录。执行历史默认仅存内存。显式设置 `OARLOOM_SQL_HISTORY=1` 或 `OARLOOM_ERROR_LOG=1` 会分别写入 SQL 或错误日志，可能包含业务数据、路径和参数。请勿上传这些文件。

## 构建与验证

```bash
dotnet run --project tests/Oarloom.CoreChecks -c Release
dotnet run --project tests/Oarloom.Smoke -c Release
dotnet run --project tools/Shot -c Release -- ./shots
dotnet run --project tools/Shot -c Release -- ./shots redis
dotnet run --project tools/Shot -c Release -- ./shots features
```

`tools/Shot` 在输出目录中为每次运行创建独立子目录，包含临时配置、演示库和界面截图。Linux 下渲染中文需要安装中文字体。外部数据库集成测试会写入或删除测试数据，仅可对专用测试实例启用 `OARLOOM_ALLOW_TEST_DB=1`。

用 Bash 运行 `./publish.sh win-x64` 或 `./publish.sh linux-x64` 可以生成自包含构建。仓库仅发布源代码和演示截图，重新分发构建产物前请核对目标平台的依赖许可。

## 代码入口

- [QueryExecutor](src/Oarloom.Core/Query/QueryExecutor.cs) 负责脚本执行和结果读取。
- [RowChangeWriter](src/Oarloom.Core/Query/RowChangeWriter.cs) 负责编辑定位、参数绑定和事务。
- [MainWindow](src/Oarloom.App/Views/MainWindow.axaml) 组织数据源、编辑器和对象详情。
- [界面测试](tools/Shot/Program.cs) 创建演示数据，并检查实际的查询与写入结果。

## 许可

Copyright 2026 oscear. 源码采用 [Apache License 2.0](LICENSE)。依赖许可和版权见[第三方声明](THIRD-PARTY-NOTICES.md)。
