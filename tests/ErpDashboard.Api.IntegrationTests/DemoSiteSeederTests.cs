using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ErpDashboard.Api.Data;
using ErpDashboard.Api.Data.Enums;
using ErpDashboard.Api.Data.Seed;
using ErpDashboard.Api.Features.Inventory.Stock;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ErpDashboard.Api.IntegrationTests;

/// Its own database: the demo site only goes into an empty one.
public sealed class DemoSiteFactory : ApiFactory, IAsyncLifetime
{
    public new async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await DemoSiteSeeder.RunAsync(Services, Services.GetRequiredService<IHostEnvironment>());
    }
}

public class DemoSiteSeederTests(DemoSiteFactory factory) : IClassFixture<DemoSiteFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Stock_AndReservations_Reconcile()
    {
        using var scope = factory.Services.CreateScope();
        var report = await scope.ServiceProvider.GetRequiredService<IStockReconciliationService>()
            .ReconcileAsync(CancellationToken.None);

        Assert.Empty(report.Mismatches);
        Assert.Empty(report.ReservationMismatches);
    }

    [Fact]
    public async Task RunningAgain_WritesNothing_AndADatabaseWithProductsIsRefused()
    {
        var env = factory.Services.GetRequiredService<IHostEnvironment>();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var before = await db.Products.CountAsync();

        await DemoSiteSeeder.RunAsync(factory.Services, env);
        Assert.Equal(before, await db.Products.CountAsync());

        // Without its accounts this is just a database that has products, like a real one.
        await db.Users.Where(u => u.Email == DemoAccounts.Manager).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, "x@demo.example"));
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => DemoSiteSeeder.RunAsync(factory.Services, env));
        }
        finally
        {
            await db.Users.Where(u => u.Email == "x@demo.example")
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, DemoAccounts.Manager));
        }
    }

    [Fact]
    public async Task Production_IsRefused() =>
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => DemoSiteSeeder.RunAsync(factory.Services, new FakeEnvironment(Environments.Production)));

    [Fact]
    public async Task WrongPasswords_DoNotLockTheSharedAccount()
    {
        for (var i = 0; i < 6; i++)
        {
            var wrong = await _client.PostAsJsonAsync("/api/auth/login", new { email = DemoAccounts.Sales, password = "wrong" });
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        await TokenAsync(DemoAccounts.Sales);
    }

    [Fact]
    public async Task Manager_Approves_Books_Ships_AndAccountantInvoices_ASeededOrder()
    {
        var manager = await TokenAsync(DemoAccounts.Manager);
        var orderId = await FirstOrderAsync(manager, OrderStatus.PendingApproval);

        await OkAsync(OrderFlow.ApproveAsync(_client, manager, orderId));
        await OkAsync(OrderFlow.SetStatusAsync(_client, manager, orderId, "Preparing"));
        var booked = await OrderFlow.SendAsync(_client, HttpMethod.Post, $"/api/orders/{orderId}/shipment", manager, null,
            new { vehicles = new[] { new { carrierId = CarrierIds.CompanyFleet } } });
        Assert.True(booked.StatusCode == HttpStatusCode.Created, await booked.Content.ReadAsStringAsync());
        await OkAsync(OrderFlow.SetStatusAsync(_client, manager, orderId, "Shipped"));

        var accountant = await TokenAsync(DemoAccounts.Accountant);
        var invoiced = await OrderFlow.SendAsync(_client, HttpMethod.Post, $"/api/invoices/from-order/{orderId}", accountant, null);
        Assert.True(invoiced.IsSuccessStatusCode, await invoiced.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(OrderStatus.Draft)]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Preparing)]
    public async Task Manager_Cancels_ASeededOpenOrder(OrderStatus status)
    {
        var manager = await TokenAsync(DemoAccounts.Manager);
        await OkAsync(OrderFlow.CancelAsync(_client, manager, await FirstOrderAsync(manager, status)));
    }

    [Fact]
    public async Task Inventory_ReceivesTheTransferAndAPurchase()
    {
        var token = await TokenAsync(DemoAccounts.Inventory);
        var transfer = await FirstIdAsync(token, "/api/stock/transfers?status=InTransit");
        await OkAsync(OrderFlow.SendAsync(_client, HttpMethod.Post, $"/api/stock/transfers/{transfer}/receive", token, null));

        var purchase = await FirstIdAsync(token, "/api/purchaseorders?status=Pending");
        await OkAsync(OrderFlow.SendAsync(_client, HttpMethod.Patch, $"/api/purchaseorders/{purchase}/status", token, null,
            new { status = "Received" }));
    }

    [Theory]
    [InlineData(DemoAccounts.Manager, "/api/employees")]
    [InlineData(DemoAccounts.Manager, "/api/departments")]
    [InlineData(DemoAccounts.Manager, "/api/suppliers")]
    [InlineData(DemoAccounts.Manager, "/api/carriers")]
    [InlineData(DemoAccounts.Manager, "/api/shipments/awaiting")]
    [InlineData(DemoAccounts.Inventory, "/api/materials")]
    [InlineData(DemoAccounts.Inventory, "/api/warehouses")]
    [InlineData(DemoAccounts.Sales, "/api/products")]
    [InlineData(DemoAccounts.Accountant, "/api/invoices?status=Draft")]
    [InlineData(DemoAccounts.Showroom, "/api/orders")]
    [InlineData(DemoAccounts.Showroom, "/api/invoices")]
    public async Task EachPage_HasSomethingToShow(string email, string url)
    {
        var items = await ItemsAsync(await TokenAsync(email), url);
        Assert.NotEqual(0, items.GetArrayLength());
    }

    [Fact]
    public async Task ShowroomUser_SeesOnlyOneShowroom()
    {
        var items = await ItemsAsync(await TokenAsync(DemoAccounts.Showroom), "/api/orders?pageSize=100");
        Assert.Single(items.EnumerateArray().Select(o => o.GetProperty("showroomId").GetGuid()).Distinct());
    }

    private Task<Guid> FirstOrderAsync(string token, OrderStatus status) => FirstIdAsync(token, $"/api/orders?status={status}");

    private async Task<Guid> FirstIdAsync(string token, string url) =>
        (await ItemsAsync(token, url))[0].GetProperty("id").GetGuid();

    private async Task<JsonElement> ItemsAsync(string token, string url)
    {
        var response = await OkAsync(OrderFlow.SendAsync(_client, HttpMethod.Get, url, token, null));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.ValueKind == JsonValueKind.Array ? body : body.GetProperty("items");
    }

    private async Task<string> TokenAsync(string email)
    {
        var response = await OkAsync(_client.PostAsJsonAsync("/api/auth/login", new { email, password = DemoAccounts.Password }));
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    private static async Task<HttpResponseMessage> OkAsync(Task<HttpResponseMessage> call)
    {
        var response = await call;
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return response;
    }
}
