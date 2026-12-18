using System.Text.Json;
using Haby.Persistence.PostgreSql;
using Xunit;

namespace Haby.Persistence.PostgreSql.Tests;

public sealed class NamedActionMemberEvidenceTests
{
    [Fact]
    public void Singleton_completion_json_omits_member_and_named_completion_authenticates_it()
    {
        var intent = new DurableActionIntentRow();
        var action = new CompletedActionEvidence(intent, new() { OperationId = "effect", State = "Succeeded" },
            new() { OperationId = "effect" }, null, new() { OperationId = "effect", Contract = "fixture/v1", Key = "fixture", Payload = "{}" });
        var catalog = new CompletedCatalogEvidence([action], [], [], [], [], [], []);
        var original = JsonSerializer.Serialize(catalog, InitialCompletionMetadata.Default.CompletedCatalogEvidence);
        Assert.DoesNotContain("ActionMember", original, StringComparison.Ordinal);
        intent.ActionMember = "service:primary";
        var named = JsonSerializer.Serialize(catalog with { Actions = [action with { ActionMember = intent.ActionMember }] },
            InitialCompletionMetadata.Default.CompletedCatalogEvidence);
        Assert.Contains("\"ActionMember\":\"service:primary\"", named, StringComparison.Ordinal);
        Assert.Equal(original, named.Replace(",\"ActionMember\":\"service:primary\"", "", StringComparison.Ordinal));
    }
}
