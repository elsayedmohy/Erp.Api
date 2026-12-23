using System.Diagnostics;

namespace ErpDashboard.Api.Data.Seed;


public sealed record DemoDataSize(
    int Orders = 50_000,
    int Invoices = 50_000,
    int Products = 300,
    int Showrooms = 120,
    int Months = 24)
{
    /// The public demo site: enough to look real, quick to rebuild every night.
    public static readonly DemoDataSize Site = new(Orders: 4_000, Invoices: 4_000, Products: 60, Showrooms: 24, Months: 12);
}

/// Two years of sales history so performance is measured on real volumes, not on 20 rows.
/// Run on purpose only, with the API stopped:  dotnet run --project src/ErpDashboard.Api -- seed-demo
///
/// It writes history straight to the tables. No business rule runs: no approval, no payment provider.
/// What it keeps consistent is what reports and the open orders need: order totals, invoice totals
/// (computed by InvoiceFactory itself), gapless invoice numbers that continue the real counter,
/// a stock ledger that reconciles, and reserved stock for every open order.
public static class DemoDataSeeder
{
    public const string SkuPrefix = "DEMO-";
    private const int RandomSeed = 20261123;   // same data on every run, so timings compare
    private const int BatchSize = 1_000;

    /// Orders wait this long before they are invoiced, so an accountant always has some to invoice.
    private const int InvoiceAfterDays = 3;

    private static readonly OrderStatus[] OpenStatuses =
        [OrderStatus.Draft, OrderStatus.PendingApproval, OrderStatus.Confirmed, OrderStatus.Preparing];

    private sealed record Item(
        string Category, string Name, string Material, int Price, int LengthCm, int WidthCm, int HeightCm, int WeightKg);

    private static readonly Item[] Items =
    [
        new("Beds", "king bed", "Beech", 18_500, 210, 190, 120, 95),
        new("Dining Rooms", "dining table", "Oak", 14_000, 200, 100, 76, 70),
        new("Living Rooms", "three-seat sofa", "Beech", 21_000, 220, 95, 90, 80),
        new("Chairs", "dining chair", "Beech", 2_400, 48, 52, 96, 7),
        new("Wardrobes", "four-door wardrobe", "MDF", 24_500, 200, 60, 220, 150),
        new("Living Rooms", "armchair", "Beech", 7_800, 85, 88, 95, 28),
        new("Living Rooms", "coffee table", "Walnut", 4_600, 110, 60, 45, 24),
        new("Beds", "single bed", "Pine", 8_200, 200, 110, 105, 50),
        new("Bedrooms", "nightstand", "Oak", 2_900, 50, 42, 55, 14),
        new("Bedrooms", "dresser with mirror", "Oak", 11_500, 130, 48, 190, 75),
        new("Office", "office desk", "MDF", 9_400, 160, 80, 75, 48),
        new("Office", "bookcase", "Pine", 6_300, 90, 35, 200, 45),
        new("Dining Rooms", "sideboard", "Walnut", 13_200, 180, 48, 90, 72),
        new("Living Rooms", "TV unit", "MDF", 8_900, 200, 42, 50, 50),
        new("Kids Rooms", "bunk bed", "Pine", 12_600, 205, 105, 165, 78),
        new("Kids Rooms", "study desk", "MDF", 4_900, 110, 60, 75, 26),
        new("Outdoor", "garden bench", "Beech", 5_200, 150, 60, 88, 24),
        new("Kitchens", "kitchen island", "Oak", 16_800, 150, 80, 90, 98),
        new("Chairs", "bar stool", "Beech", 2_100, 40, 40, 75, 6),
        new("Decor", "carved mirror frame", "Walnut", 3_400, 90, 5, 120, 11)
    ];

    private static readonly string[] Styles =
    [
        "Classic", "Modern", "Royal", "Rustic", "Nordic", "Lotus", "Arabesque", "Heritage",
        "Coastal", "Compact", "Carved", "Studio", "Palm", "Delta", "Ivory"
    ];

    // Invented names: 20 x 6 covers the 120 showrooms of the large run without a repeat.
    private static readonly string[] ShowroomNames =
    [
        "El Nour", "Lotus", "Golden Oak", "Nile View", "El Yasmin", "Cedar", "El Safa", "Palm Tree", "Sphinx", "El Amal",
        "Papyrus", "Royal Corner", "El Karam", "Blue Coast", "El Rowad", "Sunrise", "El Masa", "Old Harbour", "El Fayrouz", "Four Seasons"
    ];

    private static readonly string[] ShowroomKinds = ["Furniture", "Home", "Gallery", "Interiors", "Living", "Showroom"];

    private static readonly (string Name, Governorate Governorate)[] Cities =
    [
        ("Damietta", Governorate.Damietta), ("New Damietta", Governorate.Damietta), ("Mansoura", Governorate.Dakahlia),
        ("Cairo", Governorate.Cairo), ("Giza", Governorate.Giza), ("Alexandria", Governorate.Alexandria),
        ("Tanta", Governorate.Gharbia), ("Zagazig", Governorate.Sharqia), ("Port Said", Governorate.PortSaid)
    ];

    private static readonly (string Description, decimal Min, decimal Max)[] Services =
    [
        ("Installation", 300m, 2_500m), ("Repair visit", 250m, 1_500m), ("Custom finishing", 800m, 6_000m)
    ];

    public static async Task RunAsync(
        IServiceProvider services, IHostEnvironment environment, DemoDataSize? size = null, CancellationToken ct = default)
    {
        if (environment.IsProduction())
            throw new InvalidOperationException("Demo data is never seeded in Production.");

        size ??= new DemoDataSize();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var clock = scope.ServiceProvider.GetRequiredService<IBusinessClock>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(DemoDataSeeder));

        if (await db.Products.IgnoreQueryFilters().AnyAsync(p => p.Sku.StartsWith(SkuPrefix), ct))
        {
            logger.LogWarning("Demo data is already in this database; nothing was written.");
            return;
        }
        var stock = scope.ServiceProvider.GetRequiredService<IStockService>();   // same scope: same DbContext
        var actorId = await db.Users.Where(u => u.RoleId == RoleIds.Admin)
            .OrderBy(u => u.Email).Select(u => u.Id).FirstAsync(ct);
        var taxRate = config.GetValue<decimal>("Finance:DefaultTaxRate");
        var dueDays = config.GetValue<int>("Finance:DefaultDueDays");
        var today = clock.Today;
        var rng = new Random(RandomSeed);
        var watch = Stopwatch.StartNew();

        db.ChangeTracker.AutoDetectChangesEnabled = false;

        var (products, available) = await SeedCatalogAsync(db, stock, actorId, rng, size, ct);
        var showrooms = await SeedShowroomsAsync(db, rng, size, ct);
        var orders = BuildOrders(rng, size, today, products, showrooms);
        await ReserveAsync(db, stock, orders, available, ct);
        await InsertAsync(db, orders, ct);

        var invoices = BuildInvoices(rng, size, today, taxRate, dueDays, orders, showrooms);
        await NumberAsync(db, invoices, clock, ct);
        await InsertAsync(db, invoices, ct);
        await scope.ServiceProvider.GetRequiredService<ICacheVersions>().BumpAsync(ProductCatalog.VersionKey, ct);
        await db.Database.ExecuteSqlRawAsync("ANALYZE", ct);   // fresh planner statistics before anyone measures

        logger.LogInformation(
            "Demo data: {Products} products, {Showrooms} showrooms, {Orders} orders, {Invoices} invoices in {Seconds:N0}s.",
            products.Count, showrooms.Count, orders.Count, invoices.Count, watch.Elapsed.TotalSeconds);
    }

    // ---------- catalog and stock ----------

    private static async Task<(List<Product> Products, Dictionary<Guid, int> Available)> SeedCatalogAsync(
        AppDbContext db, IStockService stock, Guid actorId, Random rng, DemoDataSize size, CancellationToken ct)
    {
        // Names are unique, and a development database may already have some of them.
        var categories = await db.Categories.ToDictionaryAsync(c => c.Name, c => c.Id, ct);
        foreach (var name in Items.Select(i => i.Category).Distinct().Where(n => !categories.ContainsKey(n)).ToList())
            categories[name] = db.Categories.Add(new Category { Id = Guid.NewGuid(), Name = name }).Entity.Id;
        var materials = await db.Materials.ToDictionaryAsync(m => m.Name, m => m.Id, ct);
        foreach (var name in Items.Select(i => i.Material).Distinct().Where(n => !materials.ContainsKey(n)).ToList())
            materials[name] = db.Materials.Add(new Material { Id = Guid.NewGuid(), Name = name }).Entity.Id;

        var products = new List<Product>(size.Products);
        var openings = new Dictionary<Guid, int>(size.Products);

        for (var i = 1; i <= size.Products; i++)
        {
            var item = Items[(i - 1) % Items.Length];
            var style = Styles[((i - 1) % Items.Length + (i - 1) / Items.Length) % Styles.Length];
            var price = Math.Round(item.Price * (decimal)(0.85 + rng.NextDouble() * 0.4) / 50) * 50;
            var reorderLevel = rng.Next(5, 31);
            // About 8% end up below their reorder level. At least 1: a zero change is not a stock movement.
            var quantity = rng.NextDouble() < 0.08 ? rng.Next(1, reorderLevel) : rng.Next(reorderLevel, 220);

            var product = new Product
            {
                Id = Guid.NewGuid(),
                CategoryId = categories[item.Category],
                MaterialId = materials[item.Material],
                Name = $"{style} {item.Name}",
                Sku = $"{SkuPrefix}{i:D4}",
                UnitPrice = price,
                CostPrice = Math.Round(price * (decimal)(0.55 + rng.NextDouble() * 0.15), 0),
                ReorderLevel = reorderLevel,
                LengthCm = item.LengthCm,
                WidthCm = item.WidthCm,
                HeightCm = item.HeightCm,
                WeightKg = item.WeightKg
            };
            products.Add(product);
            openings.Add(product.Id, quantity);
        }

        db.Products.AddRange(products);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        // Stock changes only through IStockService (CI enforces it); it writes the balance and the ledger together.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var (productId, quantity) in openings)
            await stock.TryApplyAsync(new StockChange(
                WarehouseIds.Main, productId, quantity, StockMovementType.OpeningBalance, actorId, Reason: "Opening count"), ct);
        await transaction.CommitAsync(ct);

        return (products, openings);
    }

    private static async Task<List<Showroom>> SeedShowroomsAsync(
        AppDbContext db, Random rng, DemoDataSize size, CancellationToken ct)
    {
        var showrooms = Enumerable.Range(1, size.Showrooms).Select(i => new Showroom
        {
            Id = Guid.NewGuid(),
            Name = $"{ShowroomNames[(i - 1) % ShowroomNames.Length]} " +
                   ShowroomKinds[((i - 1) % ShowroomNames.Length + (i - 1) / ShowroomNames.Length) % ShowroomKinds.Length],
            // One in five has no email: the real case that made Email optional.
            Email = rng.NextDouble() < 0.2 ? null : $"demo-showroom-{i:D3}@example.com",
            // 019 is not a mobile prefix in Egypt: nobody can own a demo number.
            PhoneNumber = $"019{rng.Next(10_000_000, 99_999_999)}",
            Address = $"{rng.Next(1, 200)} Furniture St",
            City = Cities[rng.Next(Cities.Length)].Name,
            Country = "Egypt",
            TaxId = $"{SkuPrefix}TAX-{i:D4}"
        }).ToList();

        db.Showrooms.AddRange(showrooms);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return showrooms;
    }

    // ---------- orders ----------

    private static List<Order> BuildOrders(
        Random rng, DemoDataSize size, DateOnly today, List<Product> products, List<Showroom> showrooms)
    {
        var governorates = Cities.ToDictionary(c => c.Name, c => c.Governorate);
        var methods = new[] { PaymentMethod.Cash, PaymentMethod.CreditCard, PaymentMethod.Online };
        var dates = new DatePicker(rng, today, size.Months);
        var orders = new List<Order>(size.Orders);

        for (var i = 0; i < size.Orders; i++)
        {
            var date = dates.Next();
            var showroom = showrooms[Skewed(rng, showrooms.Count)];
            var status = StatusFor(rng, today.DayNumber - date.DayNumber);
            var lines = new List<OrderLine>();
            var used = new HashSet<int>();

            for (var l = rng.Next(1, 7); l > 0; l--)
            {
                var index = Skewed(rng, products.Count);
                if (!used.Add(index)) continue;
                var product = products[index];
                var quantity = rng.Next(1, 13);
                var gross = product.UnitPrice * quantity;
                // Most lines have no discount; the rest stay under the 10% approval threshold.
                var discount = rng.NextDouble() < 0.7 ? 0m : Math.Round(gross * (decimal)(rng.NextDouble() * 0.10), 2);

                lines.Add(new OrderLine
                {
                    Id = Guid.NewGuid(), ProductId = product.Id, ProductName = product.Name, Sku = product.Sku,
                    Quantity = quantity, UnitPrice = product.UnitPrice, Discount = discount
                });
            }

            // What makes an order wait for approval: one line over the discount limit.
            if (status == OrderStatus.PendingApproval)
                lines[0].Discount = Math.Round(lines[0].UnitPrice * lines[0].Quantity * 0.15m, 2);

            orders.Add(new Order
            {
                Id = Guid.NewGuid(),
                ShowroomId = showroom.Id,
                WarehouseId = WarehouseIds.Main,
                OrderDate = date,
                Status = status,
                PaymentMethod = methods[rng.Next(methods.Length)],
                ShippingAddress = $"{showroom.Address}, {showroom.City}",
                ShippingGovernorate = governorates[showroom.City],
                TotalAmount = lines.Sum(x => x.UnitPrice * x.Quantity - x.Discount), 
                OrderLines = lines
            });
        }

        return orders;
    }

    /// Every open order holds its stock, as if it had been placed through the API. One that no longer fits is cancelled.
    private static async Task ReserveAsync(
        AppDbContext db, IStockService stock, List<Order> orders, Dictionary<Guid, int> available, CancellationToken ct)
    {
        var reserved = new Dictionary<Guid, int>();
        foreach (var order in orders.Where(o => OpenStatuses.Contains(o.Status)))
        {
            if (order.OrderLines.Any(l => available[l.ProductId] < l.Quantity))
            {
                order.Status = OrderStatus.Cancelled;
                continue;
            }

            foreach (var line in order.OrderLines)
            {
                available[line.ProductId] -= line.Quantity;
                reserved[line.ProductId] = reserved.GetValueOrDefault(line.ProductId) + line.Quantity;
            }
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var (productId, quantity) in reserved)
            if (!await stock.TryReserveAsync(WarehouseIds.Main, productId, quantity, ct))
                throw new InvalidOperationException($"Demo product {productId} has less stock than its open orders need.");
        await transaction.CommitAsync(ct);
    }

    // Old orders are mostly delivered; the last week holds the open ones the UI works on.
    private static OrderStatus StatusFor(Random rng, int ageDays)
    {
        var r = rng.NextDouble();
        return ageDays switch
        {
            > 21 => r < 0.07 ? OrderStatus.Cancelled : r < 0.09 ? OrderStatus.Shipped : OrderStatus.Delivered,
            > 7 => r < 0.10 ? OrderStatus.Cancelled : r < 0.50 ? OrderStatus.Shipped : OrderStatus.Delivered,
            _ => r switch
            {
                < 0.10 => OrderStatus.Draft,
                < 0.18 => OrderStatus.PendingApproval,
                < 0.43 => OrderStatus.Confirmed,
                < 0.68 => OrderStatus.Preparing,
                < 0.90 => OrderStatus.Shipped,
                _ => OrderStatus.Cancelled
            }
        };
    }

    // ---------- invoices and payments ----------

    private static List<Invoice> BuildInvoices(
        Random rng, DemoDataSize size, DateOnly today, decimal taxRate, int dueDays,
        List<Order> orders, List<Showroom> showrooms)
    {
        var invoices = new List<Invoice>(size.Invoices);

        foreach (var order in orders.Where(o =>
                     o.Status is OrderStatus.Shipped or OrderStatus.Delivered && o.OrderDate <= today.AddDays(-InvoiceAfterDays)))
        {
            if (invoices.Count == size.Invoices) break;
            var lines = InvoiceFactory.BuildLines(OrderInvoiceBuilder.Lines(order.OrderLines, taxRate));
            invoices.Add(Issued(rng, today, dueDays, order.ShowroomId, order.Id, Min(order.OrderDate.AddDays(rng.Next(0, 4)), today), lines));
        }

        // Service invoices with no order make up the rest.
        var dates = new DatePicker(rng, today, size.Months);
        while (invoices.Count < size.Invoices)
        {
            var service = Services[rng.Next(Services.Length)];
            var price = Math.Round(service.Min + (decimal)rng.NextDouble() * (service.Max - service.Min), 0);
            var lines = InvoiceFactory.BuildLines([new InvoiceLineInput(null, service.Description, 1, price, taxRate)]);
            var showroom = showrooms[Skewed(rng, showrooms.Count)];
            invoices.Add(Issued(rng, today, dueDays, showroom.Id, null, dates.Next(), lines));
        }

        return invoices;
    }

    private static Invoice Issued(
        Random rng, DateOnly today, int dueDays, Guid showroomId, Guid? orderId, DateOnly date, List<InvoiceLine> lines)
    {
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            OrderId = orderId,
            ShowroomId = showroomId,
            InvoiceDate = date,
            DueDate = date.AddDays(dueDays),
            Status = InvoiceStatus.Issued,
            IssuedAt = AtUtc(date, 10),
            InvoiceLines = lines,
            TotalAmount = InvoiceFactory.CalculateTotal(lines)
        };

        // About 82% paid in full, 6% part paid, 12% unpaid: old unpaid ones are the overdue report.
        var r = rng.NextDouble();
        var amount = r < 0.82 ? invoice.TotalAmount
            : r < 0.88 ? Math.Round(invoice.TotalAmount * (decimal)(0.3 + rng.NextDouble() * 0.4), 2)
            : 0m;
        if (amount > 0)
        {
            var paidOn = Min(date.AddDays(rng.Next(0, dueDays + 15)), today);
            invoice.Payments.Add(new InvoicePayment
            {
                Id = Guid.NewGuid(), Amount = amount, PaymentDate = paidOn,
                Method = rng.NextDouble() < 0.6 ? PaymentMethod.Cash : PaymentMethod.CreditCard,
                RecordedAt = AtUtc(paidOn, 12)
            });
        }

        return invoice;
    }

    /// Gapless numbers in date order, continuing whatever the real counter already issued that year.
    private static async Task NumberAsync(AppDbContext db, List<Invoice> invoices, IBusinessClock clock, CancellationToken ct)
    {
        var counters = await db.DocumentNumberCounters.Where(c => c.Series == "INV").ToDictionaryAsync(c => c.Year, ct);

        foreach (var year in invoices.GroupBy(i => i.InvoiceDate.Year).OrderBy(g => g.Key))
        {
            var last = counters.TryGetValue(year.Key, out var counter) ? counter.LastNumber : 0;
            foreach (var invoice in year.OrderBy(i => i.InvoiceDate).ThenBy(i => i.Id))
                invoice.Number = $"INV-{year.Key}-{++last:D6}";

            if (counter is null)
                db.DocumentNumberCounters.Add(new DocumentNumberCounter { Series = "INV", Year = year.Key, LastNumber = last });
            else
            {
                counter.LastNumber = last;
                db.Entry(counter).State = EntityState.Modified;
            }
        }

        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    // ---------- helpers ----------

    private static async Task InsertAsync<T>(AppDbContext db, List<T> rows, CancellationToken ct) where T : class
    {
        foreach (var batch in rows.Chunk(BatchSize))
        {
            db.AddRange(batch);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
    }

    /// A few showrooms and products get most of the business, as in real sales (roughly 80/20).
    private static int Skewed(Random rng, int count) => (int)(count * Math.Pow(rng.NextDouble(), 2.2));

    private static DateOnly Min(DateOnly a, DateOnly b) => a < b ? a : b;

    private static DateTime AtUtc(DateOnly date, int hour) =>
        DateTime.SpecifyKind(date.ToDateTime(new TimeOnly(hour, 0)), DateTimeKind.Utc);

    /// Dates over the last N months: business grows about 3% a month, and Q4 sells a quarter more.
    private sealed class DatePicker
    {
        private readonly Random _rng;
        private readonly DateOnly _today;
        private readonly DateOnly[] _monthStarts;
        private readonly double[] _cumulative;

        public DatePicker(Random rng, DateOnly today, int months)
        {
            _rng = rng;
            _today = today;
            var thisMonth = new DateOnly(today.Year, today.Month, 1);
            _monthStarts = Enumerable.Range(0, months).Select(i => thisMonth.AddMonths(i - months + 1)).ToArray();

            // The current month only gets its elapsed share; otherwise the 1st would hold a month of orders.
            var elapsed = today.Day / (double)DateTime.DaysInMonth(today.Year, today.Month);
            var weights = _monthStarts.Select((m, i) =>
                Math.Pow(1.03, i) * (m.Month >= 10 ? 1.25 : 1.0) * (m == thisMonth ? elapsed : 1.0)).ToArray();
            var total = weights.Sum();
            var running = 0.0;
            _cumulative = weights.Select(w => running += w / total).ToArray();
        }

        public DateOnly Next()
        {
            var r = _rng.NextDouble();
            var month = Array.FindIndex(_cumulative, c => r <= c);
            var start = _monthStarts[month < 0 ? ^1 : month];
            var last = Min(start.AddMonths(1).AddDays(-1), _today);
            return start.AddDays(_rng.Next(0, last.DayNumber - start.DayNumber + 1));
        }
    }
}