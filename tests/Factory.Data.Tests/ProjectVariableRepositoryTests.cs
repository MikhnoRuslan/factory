using System.Security.Cryptography;
using Factory.Domain;
using Factory.Domain.Variables;
using Factory.Testing;

namespace Factory.Data.Tests;

/// <summary>A project's environment variables (T-045): encrypted at rest, saved as a whole set, changes keep their author.</summary>
public sealed class ProjectVariableRepositoryTests(PostgresFixture postgres) : DatabaseTest(postgres)
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    private ProjectVariableRepository _variables = null!;
    private long _project;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        _variables = new ProjectVariableRepository(DataSource, new VariableCipher(Key));
        _project = (await new ProjectRepository(DataSource).AddAsync(TestData.Project("orders-api"), ProfileSource.Default, "{}", cancellationToken: Ct)).Id;
    }

    [Fact]
    public async Task Values_are_stored_encrypted_and_read_back()
    {
        await _variables.SaveAsync(_project, [new VariableChange("ConnectionStrings__Db", "Host=db;Password=hunter22", true, false)], "local", Ct);

        await using var command = DataSource.CreateCommand($"SELECT value FROM project_variables WHERE project_id = {_project}");
        var raw = (byte[])(await command.ExecuteScalarAsync(Ct))!;
        Assert.DoesNotContain("hunter22", System.Text.Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
        var variable = Assert.Single(await _variables.ValuesAsync(_project, Ct));
        Assert.Equal(new ProjectVariable("ConnectionStrings__Db", "Host=db;Password=hunter22", true, false), variable);
    }

    [Fact]
    public async Task Saving_replaces_the_set_and_keeps_the_author_of_what_did_not_change()
    {
        await _variables.SaveAsync(_project, [new VariableChange("A", "1", false, true), new VariableChange("B", "2", false, true)], "alice", Ct);

        var saved = await _variables.SaveAsync(_project, [new VariableChange("A", "1", false, true), new VariableChange("C", "3", true, false)], "bob", Ct);

        Assert.Equal(["A", "C"], saved.Select(v => v.Variable.Name));
        Assert.Equal(["alice", "bob"], saved.Select(v => v.UpdatedBy));
    }

    [Fact]
    public async Task A_kept_secret_follows_a_rename_and_cannot_be_made_visible_without_its_value()
    {
        await _variables.SaveAsync(_project, [new VariableChange("Db", "secret-value", true, false)], "local", Ct);

        await _variables.SaveAsync(_project, [new VariableChange("Main", null, true, false, Previous: "Db")], "local", Ct);

        Assert.Equal(new ProjectVariable("Main", "secret-value", true, false), Assert.Single(await _variables.ValuesAsync(_project, Ct)));
        var refused = await Assert.ThrowsAsync<VariablesRejectedException>(() =>
            _variables.SaveAsync(_project, [new VariableChange("Main", null, false, false)], "local", Ct));
        Assert.Equal(("variable_value_missing", "Main"), (refused.Code, refused.Name));
    }

    [Fact]
    public async Task Another_key_or_flags_changed_in_the_database_cannot_read_the_values()
    {
        await _variables.SaveAsync(_project, [new VariableChange("A", "value", true, false)], "local", Ct);

        var other = new ProjectVariableRepository(DataSource, new VariableCipher(RandomNumberGenerator.GetBytes(32)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.ValuesAsync(_project, Ct));

        await using var flip = DataSource.CreateCommand($"UPDATE project_variables SET secret = false WHERE project_id = {_project}");
        await flip.ExecuteNonQueryAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _variables.ValuesAsync(_project, Ct));
    }
}
