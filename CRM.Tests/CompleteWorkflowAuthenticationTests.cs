using CRM.Data;
using CRM.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CRM.Tests;

public sealed partial class AuthenticationTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task CompleteWorkflow_new_contact_associations_recheck_type_and_scope_after_lock(
        bool propertyTarget, bool replacement, bool ownershipChanges)
    {
        var f = await Part02Fixture();
        var target = await WorkflowContact("interleaved-contact@example.com", propertyTarget ? "Seller" : "Buyer");
        var other = await Part06Agent("interleaved-owner@example.com");
        var fired = false;
        _connection.CreateFunction("complete_contact_interleaving", () => { fired = true; return 0; });
        // A controlled SQLite interleaving changes the Contact at the lock checkpoint,
        // after MVC's optimistic reads. Real cross-connection PostgreSQL ordering is
        // verified separately; this test does not claim provider concurrency proof.
        await using (var setup = _app.Services.CreateAsyncScope())
        {
            var assignment = ownershipChanges ? $"\"OwnerId\"={other}" : $"\"Type\"='{(propertyTarget ? "Buyer" : "Seller")}'";
            // SQLite trigger DDL cannot bind values. Only typed fixture IDs and
            // the fixed assignment choices above enter this test-owned SQL.
            var trigger = $"""
                CREATE TRIGGER complete_contact_interleaving BEFORE UPDATE OF "Status" ON "Contacts"
                WHEN NEW."Id"={target} BEGIN
                    SELECT complete_contact_interleaving();
                    UPDATE "Contacts" SET {assignment} WHERE "Id"={target};
                END;
                """;
            await setup.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.ExecuteSqlRawAsync(trigger);
        }

        TestResponse response;
        if (propertyTarget)
            response = await Send(replacement ? "PUT" : "POST", replacement ? $"/api/Properties/{f.Property}" : "/api/Properties",
                new { address = "Interleaved listing", city = "Makati", propertyType = "Condominium", sellerContactId = target,
                    listingAgentId = f.Agent, status = replacement ? "Available" : "Draft", price = replacement ? (decimal?)2600000 : null }, await Csrf());
        else
            response = await Send(replacement ? "PUT" : "POST", replacement ? $"/api/Opportunities/{f.Opportunity}" : "/api/Opportunities",
                new { buyerContactId = target, propertyId = f.Property, agentId = (int?)f.Agent, stageId = (int?)1 }, await Csrf());

        Assert.True(fired, "The controlled Contact-change checkpoint must actually run.");
        Assert.Equal(400, response.Status);
        Assert.True(response.Json.GetProperty("errors").TryGetProperty(propertyTarget ? "SellerContactId" : "BuyerContactId", out _));
        Assert.DoesNotContain("interleaved-owner@example.com", response.Body);
        await using var verify = _app.Services.CreateAsyncScope();
        var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(f.Seller, (await db.Properties.SingleAsync()).SellerContactId);
        Assert.Equal(f.Buyer, (await db.Opportunities.SingleAsync()).BuyerContactId);
        Assert.Single(await db.Activities.ToListAsync()); // Earlier publication only; rejection has no history/status side effect.
        Assert.Equal("Lead", (await db.Contacts.SingleAsync(c => c.Id == target)).Status);
    }

    [Fact]
    public async Task CompleteWorkflow_manager_can_retain_inactive_owners_but_cannot_create_or_reassign_to_them()
    {
        var f = await Part02Fixture();
        var active = await Part06Agent("active-replacement@example.com");
        await SignInWorkflowManager();
        await using (var scope = _app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.Where(u => u.Id == f.Agent)
                .ExecuteUpdateAsync(set => set.SetProperty(u => u.IsActive, false));

        async Task<TestResponse> ContactOwner(int owner) => await Send("PUT", $"/api/Contacts/{f.Buyer}", new {
            firstName = "Retained", lastName = "Buyer", email = "part02-buyer@example.com", type = "Buyer", source = "Website", ownerId = owner
        }, await Csrf());
        async Task<TestResponse> PropertyOwner(int owner) => await WorkflowPublish(f.Property, f.Seller, owner, 2600000);
        async Task<TestResponse> OpportunityOwner(int owner) => await Part02Move(f.Opportunity, f.Buyer, f.Property, owner, 1, 2500000);

        foreach (var (response, field) in new[] {
            (await ContactOwner(f.Agent), "ownerId"), (await PropertyOwner(f.Agent), "listingAgentId"), (await OpportunityOwner(f.Agent), "agentId") })
        {
            Assert.Equal(200, response.Status); Assert.Equal(f.Agent, response.Json.GetProperty(field).GetInt32());
        }
        Assert.Equal(400, (await Send("POST", "/api/Contacts", new {
            firstName = "New", lastName = "Buyer", email = "inactive-new-owner@example.com", type = "Buyer", source = "Website", ownerId = f.Agent
        }, await Csrf())).Status);
        Assert.Equal(400, (await Send("POST", "/api/Properties", new {
            address = "Inactive assignment", city = "Makati", propertyType = "Condominium", sellerContactId = f.Seller, listingAgentId = f.Agent
        }, await Csrf())).Status);
        var anotherBuyer = await WorkflowContact("inactive-default-buyer@example.com", "Buyer", active);
        foreach (var explicitAgent in new int?[] { f.Agent, null })
        {
            // The omitted default is independently checked below with an inactive buyer owner.
            if (explicitAgent is null)
                await using (var scope = _app.Services.CreateAsyncScope())
                    await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Contacts.Where(c => c.Id == anotherBuyer)
                        .ExecuteUpdateAsync(set => set.SetProperty(c => c.OwnerId, f.Agent));
            Assert.Equal(400, (await Send("POST", "/api/Opportunities", new {
                buyerContactId = anotherBuyer, propertyId = f.Property, agentId = explicitAgent
            }, await Csrf())).Status);
        }

        // Once reassigned to a valid active Agent, the inactive historical owner
        // is again a new assignment and must be rejected in every touched module.
        Assert.Equal(200, (await ContactOwner(active)).Status);
        Assert.Equal(200, (await PropertyOwner(active)).Status);
        Assert.Equal(200, (await OpportunityOwner(active)).Status);
        Assert.Equal(400, (await ContactOwner(f.Agent)).Status);
        Assert.Equal(400, (await PropertyOwner(f.Agent)).Status);
        Assert.Equal(400, (await OpportunityOwner(f.Agent)).Status);
        await using var verify = _app.Services.CreateAsyncScope(); var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(active, (await db.Contacts.SingleAsync(c => c.Id == f.Buyer)).OwnerId);
        Assert.Equal(active, (await db.Properties.SingleAsync()).ListingAgentId);
        Assert.Equal(active, (await db.Opportunities.SingleAsync()).AgentId);
        var inactive = await db.Users.SingleAsync(u => u.Id == f.Agent); Assert.False(inactive.IsActive); Assert.False(inactive.IsDeleted);
    }

    [Fact]
    public async Task CompleteWorkflow_omitted_opportunity_agent_uses_fresh_locked_buyer_owner()
    {
        var f = await Part02Fixture();
        var buyer = await WorkflowContact("fresh-default@example.com");
        var newOwner = await Part06Agent("fresh-default-owner@example.com");
        await SignInWorkflowManager();
        await using (var setup = _app.Services.CreateAsyncScope())
        {
            var trigger = $"""
                CREATE TRIGGER complete_default_change BEFORE UPDATE OF "Status" ON "Contacts"
                WHEN NEW."Id"={buyer} BEGIN
                    UPDATE "Contacts" SET "OwnerId"={newOwner} WHERE "Id"={buyer};
                END;
                """;
            await setup.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.ExecuteSqlRawAsync(trigger);
        }
        var created = await Send("POST", "/api/Opportunities", new { buyerContactId = buyer, propertyId = f.Property }, await Csrf());
        Assert.Equal(201, created.Status); Assert.Equal(newOwner, created.Json.GetProperty("agentId").GetInt32());
        await using var verify = _app.Services.CreateAsyncScope();
        Assert.Equal(newOwner, (await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Contacts.SingleAsync(c => c.Id == buyer)).OwnerId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompleteWorkflow_valid_reference_prevents_later_incompatible_contact_type(bool propertyTarget)
    {
        var f = await Part02Fixture();
        var type = propertyTarget ? "Seller" : "Buyer";
        var target = await WorkflowContact("reference-first@example.com", type);
        int child;
        if (propertyTarget) child = await WorkflowDraft(target);
        else
        {
            var created = await Send("POST", "/api/Opportunities", new { buyerContactId = target, propertyId = f.Property }, await Csrf());
            Assert.Equal(201, created.Status); child = created.Json.GetProperty("id").GetInt32();
        }
        var rejected = await Send("PUT", $"/api/Contacts/{target}", new {
            firstName = "Workflow", lastName = type, email = "reference-first@example.com", type = propertyTarget ? "Buyer" : "Seller",
            source = "Website", ownerId = f.Agent
        }, await Csrf());
        Assert.Equal(400, rejected.Status); Assert.True(rejected.Json.GetProperty("errors").TryGetProperty("Type", out _));
        await using var verify = _app.Services.CreateAsyncScope(); var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(type, (await db.Contacts.SingleAsync(c => c.Id == target)).Type);
        if (propertyTarget) Assert.Equal(target, (await db.Properties.SingleAsync(p => p.Id == child)).SellerContactId);
        else Assert.Equal(target, (await db.Opportunities.SingleAsync(o => o.Id == child)).BuyerContactId);
    }
}
