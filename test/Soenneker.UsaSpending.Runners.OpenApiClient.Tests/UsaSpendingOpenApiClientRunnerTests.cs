using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Soenneker.UsaSpending.Runners.OpenApiClient.Utils;

namespace Soenneker.UsaSpending.Runners.OpenApiClient.Tests;

public sealed class UsaSpendingOpenApiClientRunnerTests
{
    [Test]
    public async Task ParsesReferenceAndBlocksContractLoss()
    {
        var catalog = new BlueprintCatalog();
        catalog.Add("sample.md", """
            # Sample [/api/v2/sample/{id}/{?year}]
            ## GET
            + Parameters
                + year (optional, number)
            + Response 200 (application/json)
                + Attributes (object)
                    + results (required, array[Entry])
            # Data Structures
            ## Entry (object)
            + amount (required, number)
            """);
        JsonObject spec = catalog.Build();
        await Assert.That(spec["paths"]!["/api/v2/sample/{id}/"]!["get"]!["parameters"]!.AsArray().Count).IsEqualTo(2);
        await Assert.That(spec["components"]!["schemas"]!["SampleTypeEntry"]!["properties"]!["amount"]!["type"]!.ToString()).IsEqualTo("number");
        ContractGuard.Validate(spec, null);
        JsonObject next = spec.DeepClone().AsObject();
        ContractGuard.Validate(next, spec);
        next["paths"] = new JsonObject { ["/other"] = JsonNode.Parse("""{"get":{"responses":{"200":{"description":"OK"}}}}""") };
        await Assert.That(() => ContractGuard.Validate(next, spec)).Throws<InvalidDataException>();
    }
}
