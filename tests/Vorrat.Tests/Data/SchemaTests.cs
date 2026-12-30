// SPDX-License-Identifier: MIT
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;

namespace Vorrat.Tests.Data;

/// <summary>Regeln für das Schema aller Module.</summary>
public sealed class SchemaTests
{
    /// <summary>Wer eine Spalte mit Geheimnis oder Inhalt anlegt und nicht anmeldet, verlöre sie beim Schlüsselwechsel oder beim Aufräumen.</summary>
    [Fact]
    public async Task Every_secret_and_every_content_is_registered()
    {
        await using var server = await VorratFixture.StartAsync();
        var columns = await server.Db.ReadAsync(r => r.QueryAsync<Column>("SELECT m.name AS table_name, c.name AS column_name FROM sqlite_master m JOIN pragma_table_info(m.name) c WHERE m.type = 'table' ORDER BY 1, 2"));
        var secrets = server.Get<IEnumerable<SecretColumn>>().Select(s => $"{s.Table}.{s.Column}").ToHashSet(StringComparer.Ordinal);
        var contents = server.Get<IEnumerable<ContentReference>>().Select(s => $"{s.Table}.{s.Column}").ToHashSet(StringComparer.Ordinal);
        Assert.Equal([], columns.Where(c => c.ColumnName.EndsWith("password", StringComparison.Ordinal) || c.ColumnName == "secret").Select(c => $"{c.TableName}.{c.ColumnName}").Except(secrets));
        Assert.Equal([], columns.Where(c => c.ColumnName.EndsWith("_sha256", StringComparison.Ordinal)).Select(c => $"{c.TableName}.{c.ColumnName}").Except(contents));
        Assert.All(secrets.Concat(contents), s => Assert.Contains(columns, c => $"{c.TableName}.{c.ColumnName}" == s));
    }

    private sealed class Column
    {
        public string TableName { get; set; } = "";
        public string ColumnName { get; set; } = "";
    }
}
