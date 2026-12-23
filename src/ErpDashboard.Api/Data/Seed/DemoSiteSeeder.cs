namespace ErpDashboard.Api.Data.Seed;

/// The accounts a visitor signs in with. The password is public on purpose: the portal shows it.
public static class DemoAccounts
{
    public const string Password = "Try-the-demo-1";
    public const string Manager = "manager@demo.example";
    public const string Sales = "sales@demo.example";
    public const string Inventory = "inventory@demo.example";
    public const string Accountant = "accountant@demo.example";
    public const string Showroom = "showroom@demo.example";
}

/// Fills an empty database for the public demo site: the small demo data set, everything the other
/// pages show, and one account per role a visitor can try. There is no admin among them: an admin
/// could change the other accounts.
///   dotnet run --project src/ErpDashboard.Api -- seed-demo site
public static class DemoSiteSeeder
{
    private const int RandomSeed = 20261223;

    private static readonly Dictionary<Governorate, decimal> FleetPrices = new()
    {
        [Governorate.Damietta] = 900m, [Governorate.Dakahlia] = 1_400m, [Governorate.PortSaid] = 1_500m,
        [Governorate.Gharbia] = 1_900m, [Governorate.Sharqia] = 1_900m, [Governorate.Cairo] = 2_800m,
        [Governorate.Giza] = 3_000m, [Governorate.Alexandria] = 3_100m
    };

    public static async Task RunAsync(
        IServiceProvider services, IHostEnvironment environment, DemoDataSize? size = null, CancellationToken ct = default)
    {
        if (environment.IsProduction())
            throw new InvalidOperationException("Demo data is never seeded in Production.");

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(DemoSiteSeeder));

        if (await db.Users.AnyAsync(u => u.Email == DemoAccounts.Manager, ct))
        {
            logger.LogWarning("The demo site is already in this database; nothing was written.");
            return;
        }
        // Everyone knows the demo password, so these accounts must never land next to real data.
        if (await db.Products.IgnoreQueryFilters().AnyAsync(ct))
            throw new InvalidOperationException("The demo site needs an empty database; this one already has products.");

        await DemoDataSeeder.RunAsync(services, environment, size ?? DemoDataSize.Site, ct);

        var stock = scope.ServiceProvider.GetRequiredService<IStockService>();   // same scope: same DbContext
        var numbers = scope.ServiceProvider.GetRequiredService<IDocumentNumberGenerator>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var today = scope.ServiceProvider.GetRequiredService<IBusinessClock>().Today;
        var rng = new Random(RandomSeed);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var cairo = new Warehouse { Id = Guid.NewGuid(), Code = "CAIRO", Name = "Cairo warehouse" };
        db.Warehouses.Add(cairo);
        await db.SaveChangesAsync(ct);

        var staff = await AddAccountsAsync(db, userManager, cairo.Id, ct);
        AddEmployees(db, rng, today);
        var carriers = await AddCarriersAsync(db, ct);
        await AddOrderHistoryAsync(db, numbers, rng, staff, carriers, ct);
        await AddPurchasingAsync(db, stock, rng, staff.Inventory, today, ct);
        await AddTransfersAsync(db, stock, cairo.Id, staff.Inventory, ct);
        await AddDraftInvoicesAsync(db, scope.ServiceProvider.GetRequiredService<IOptions<FinanceSettings>>().Value, today, ct);

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        logger.LogInformation("The demo site is ready.");
    }

    private sealed record Staff(Guid Manager, Guid Sales, Guid Inventory);

    private static async Task<Staff> AddAccountsAsync(
        AppDbContext db, UserManager<User> userManager, Guid cairoId, CancellationToken ct)
    {
        // The first showroom buys the most, so its user has plenty to look at.
        var showroomId = await db.Showrooms.IgnoreQueryFilters([QueryFilters.Showroom])
            .OrderBy(s => s.TaxId).Select(s => s.Id).FirstAsync(ct);

        var manager = await AddAsync(DemoAccounts.Manager, "Mona", "Manager", RoleIds.Manager);
        var sales = await AddAsync(DemoAccounts.Sales, "Sami", "Sales", RoleIds.Sales);
        var inventory = await AddAsync(DemoAccounts.Inventory, "Ines", "Inventory", RoleIds.InventoryManager);
        await AddAsync(DemoAccounts.Accountant, "Adel", "Accountant", RoleIds.Accountant);
        await AddAsync(DemoAccounts.Showroom, "Salma", "Showroom", RoleIds.ShowroomUser, showroomId);

        foreach (var userId in new[] { manager, sales, inventory })
            db.UserWarehouses.AddRange(
                new UserWarehouse { UserId = userId, WarehouseId = WarehouseIds.Main },
                new UserWarehouse { UserId = userId, WarehouseId = cairoId });
        await db.SaveChangesAsync(ct);
        return new Staff(manager, sales, inventory);

        async Task<Guid> AddAsync(string email, string firstName, string lastName, Guid roleId, Guid? showroom = null)
        {
            var user = new User
            {
                UserName = email, Email = email, EmailConfirmed = true,
                FirstName = firstName, LastName = lastName, RoleId = roleId, ShowroomId = showroom
            };
            Ensure(await userManager.CreateAsync(user, DemoAccounts.Password));
            // Shared by every visitor: five wrong passwords from one must not lock out the rest.
            Ensure(await userManager.SetLockoutEnabledAsync(user, false));
            return user.Id;
        }

        static void Ensure(IdentityResult result)
        {
            if (!result.Succeeded)
                throw new InvalidOperationException(
                    "Demo account failed: " + string.Join("; ", result.Errors.Select(e => e.Description)));
        }
    }

    private static void AddEmployees(AppDbContext db, Random rng, DateOnly today)
    {
        (string Department, string Position, decimal Salary, string First, string Last)[] people =
        [
            ("Production", "Workshop supervisor", 16_000m, "Hassan", "Farouk"), ("Production", "Carpenter", 9_500m, "Omar", "Saleh"),
            ("Production", "Carpenter", 9_200m, "Youssef", "Adly"), ("Production", "Upholsterer", 8_800m, "Karim", "Nabil"),
            ("Production", "Finishing painter", 8_600m, "Tarek", "Gamal"), ("Warehouse", "Storekeeper", 8_000m, "Mahmoud", "Reda"),
            ("Warehouse", "Loader", 6_500m, "Ali", "Hamdy"), ("Sales", "Sales representative", 10_500m, "Nadia", "Fouad"),
            ("Sales", "Sales representative", 10_200m, "Rania", "Magdy"), ("Finance", "Accountant", 12_000m, "Heba", "Lotfy"),
            ("Transport", "Driver", 7_800m, "Samir", "Zaki"), ("Transport", "Driver", 7_600m, "Walid", "Amin")
        ];

        var departments = people.Select(p => p.Department).Distinct()
            .ToDictionary(n => n, n => new Department { Id = Guid.NewGuid(), Name = n });
        db.Departments.AddRange(departments.Values);
        db.Employees.AddRange(people.Select(p => new Employee
        {
            Id = Guid.NewGuid(),
            FirstName = p.First,
            LastName = p.Last,
            Email = $"{p.First}.{p.Last}@demo.example".ToLowerInvariant(),
            PhoneNumber = Phone(rng),
            DepartmentId = departments[p.Department].Id,
            Position = p.Position,
            Salary = p.Salary,
            HireDate = today.AddDays(-rng.Next(90, 3_000))
        }));
    }

    private static async Task<List<Carrier>> AddCarriersAsync(AppDbContext db, CancellationToken ct)
    {
        var fleet = await db.Carriers.SingleAsync(c => c.Id == CarrierIds.CompanyFleet, ct);
        var delta = new Carrier { Id = Guid.NewGuid(), Name = "Delta Freight", Phone = "01900000001" };
        // Serves the big cities only, so a quote also shows a carrier without a price.
        var capital = new Carrier { Id = Guid.NewGuid(), Name = "Capital Movers", Phone = "01900000002" };
        db.Carriers.AddRange(delta, capital);

        foreach (var governorate in Enum.GetValues<Governorate>())
        {
            var price = FleetPrices.GetValueOrDefault(governorate, 5_500m);
            AddRate(fleet, governorate, price);
            AddRate(delta, governorate, price * 1.15m);
            if (governorate is Governorate.Cairo or Governorate.Giza or Governorate.Alexandria)
                AddRate(capital, governorate, price * 0.95m);
        }

        await db.SaveChangesAsync(ct);
        return [fleet, delta, capital];

        void AddRate(Carrier carrier, Governorate governorate, decimal price) => db.CarrierRates.Add(new CarrierRate
        {
            Id = Guid.NewGuid(), CarrierId = carrier.Id, Governorate = governorate, VehiclePrice = price
        });
    }

    /// Who moved each order and when, and the shipment behind every order that left the factory.
    private static async Task AddOrderHistoryAsync(
        AppDbContext db, IDocumentNumberGenerator numbers, Random rng, Staff staff, List<Carrier> carriers, CancellationToken ct)
    {
        var allOrders = db.Orders.IgnoreQueryFilters([QueryFilters.Showroom]);
        await allOrders.ExecuteUpdateAsync(s => s.SetProperty(o => o.CreatedById, staff.Sales), ct);

        var orders = await allOrders.AsNoTracking().OrderBy(o => o.OrderDate).ThenBy(o => o.Id)
            .Select(o => new { o.Id, o.Status, o.OrderDate, Governorate = o.ShippingGovernorate!.Value })
            .ToListAsync(ct);
        var now = DateTime.UtcNow;

        foreach (var order in orders)
        {
            OrderStatus? from = null;
            var path = PathTo(order.Status);
            for (var step = 0; step < path.Length; step++)
            {
                var to = path[step];
                db.OrderStatusChanges.Add(new OrderStatusChange
                {
                    Id = Guid.NewGuid(), OrderId = order.Id, FromStatus = from, ToStatus = to,
                    ChangedById = step < 2 ? staff.Sales : staff.Manager,
                    ChangedAt = At(step),
                    Reason = to == OrderStatus.Cancelled ? "The showroom changed its mind" : null
                });
                from = to;
            }

            // Half of the orders in preparation still wait for a truck: that is the visitor's job.
            var left = order.Status is OrderStatus.Shipped or OrderStatus.Delivered;
            if (!left && !(order.Status == OrderStatus.Preparing && rng.Next(2) == 0)) continue;

            var carrier = carriers[rng.Next(4) == 0 ? 1 : 0];
            var price = carrier.Rates.Single(r => r.Governorate == order.Governorate).VehiclePrice;
            db.Shipments.Add(new Shipment
            {
                Id = Guid.NewGuid(),
                OrderId = order.Id,
                TrackingNumber = await numbers.NextAsync("SHP", order.OrderDate.Year, ct),
                Status = ShipmentStatus.Booked,
                Governorate = order.Governorate,
                TotalCost = price,
                BookedAt = At(2),
                BookedById = staff.Manager,
                Vehicles =
                [
                    new ShipmentVehicle { Id = Guid.NewGuid(), CarrierId = carrier.Id, CarrierName = carrier.Name, Price = price }
                ]
            });

            // Six hours apart, and never in the future for an order placed today.
            DateTime At(int step)
            {
                var planned = DateTime.SpecifyKind(order.OrderDate.ToDateTime(new TimeOnly(8, 0)), DateTimeKind.Utc).AddHours(6 * step);
                var latest = now.AddMinutes(step - 10);
                return planned < latest ? planned : latest;
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private static OrderStatus[] PathTo(OrderStatus status) => status switch
    {
        OrderStatus.Draft => [OrderStatus.Draft],
        OrderStatus.PendingApproval => [OrderStatus.Draft, OrderStatus.PendingApproval],
        OrderStatus.Confirmed => [OrderStatus.Draft, OrderStatus.Confirmed],
        OrderStatus.Cancelled => [OrderStatus.Draft, OrderStatus.Confirmed, OrderStatus.Cancelled],
        OrderStatus.Preparing => [OrderStatus.Draft, OrderStatus.Confirmed, OrderStatus.Preparing],
        OrderStatus.Shipped => [OrderStatus.Draft, OrderStatus.Confirmed, OrderStatus.Preparing, OrderStatus.Shipped],
        _ => [OrderStatus.Draft, OrderStatus.Confirmed, OrderStatus.Preparing, OrderStatus.Shipped, OrderStatus.Delivered]
    };

    private static async Task AddPurchasingAsync(
        AppDbContext db, IStockService stock, Random rng, Guid actorId, DateOnly today, CancellationToken ct)
    {
        Supplier[] suppliers =
        [
            NewSupplier("North Pier Timber", "Fady Aziz", PaymentTerms.Prepaid),
            NewSupplier("Delta Boards", "Laila Samy", PaymentTerms.DueOnReceipt),
            NewSupplier("Brass and Hinge Supply", "Ramy Shawky", PaymentTerms.CashOnDelivery),
            NewSupplier("Soft Seat Fabrics", "Dina Helmy", PaymentTerms.DueOnReceipt)
        ];
        db.Suppliers.AddRange(suppliers);

        var products = await db.Products.AsNoTracking().OrderBy(p => p.Sku).ToListAsync(ct);
        for (var i = 0; i < 24; i++)
        {
            var orderDate = today.AddDays(-4 * i);
            var order = new PurchaseOrder
            {
                Id = Guid.NewGuid(),
                SupplierId = suppliers[i % suppliers.Length].Id,
                WarehouseId = WarehouseIds.Main,
                OrderDate = orderDate,
                ExpectedDelivery = orderDate.AddDays(14),
                // The newest ones wait to be received.
                Status = i < 5 ? PurchaseOrderStatus.Pending
                    : i % 9 == 0 ? PurchaseOrderStatus.Cancelled
                    : PurchaseOrderStatus.Received,
                PurchaseLines = Enumerable.Range(0, 3).Select(l => products[(i * 3 + l) % products.Count]).Distinct()
                    .Select(p => new PurchaseLine
                    {
                        Id = Guid.NewGuid(), ProductId = p.Id, Quantity = rng.Next(5, 26), UnitCost = p.CostPrice
                    }).ToList()
            };
            order.TotalAmount = order.PurchaseLines.Sum(l => l.Quantity * l.UnitCost);
            db.PurchaseOrders.Add(order);

            if (order.Status == PurchaseOrderStatus.Received)
                foreach (var line in order.PurchaseLines)
                    await stock.TryApplyAsync(new StockChange(
                        order.WarehouseId, line.ProductId, line.Quantity, StockMovementType.PurchaseReceipt, actorId, order.Id), ct);
        }

        Supplier NewSupplier(string name, string contact, PaymentTerms terms) => new()
        {
            Id = Guid.NewGuid(), Name = name, ContactName = contact, PaymentTerms = terms, Phone = Phone(rng),
            Email = $"orders@{name.Replace(" ", "").ToLowerInvariant()}.example"
        };
    }

    /// One transfer that arrived and one on the road, for the visitor to receive.
    private static async Task AddTransfersAsync(
        AppDbContext db, IStockService stock, Guid cairoId, Guid actorId, CancellationToken ct)
    {
        var plenty = await db.WarehouseStocks.AsNoTracking()
            .Where(s => s.WarehouseId == WarehouseIds.Main)
            .OrderByDescending(s => s.Quantity - s.Reserved).ThenBy(s => s.ProductId)
            .Select(s => s.ProductId).Take(12).ToListAsync(ct);

        await SendAsync(plenty.Take(8), StockTransferStatus.Received, "Opening the Cairo warehouse", daysAgo: 10);
        await SendAsync(plenty.Skip(8), StockTransferStatus.InTransit, "Cairo is running low", daysAgo: 1);

        async Task SendAsync(IEnumerable<Guid> productIds, StockTransferStatus status, string reason, int daysAgo)
        {
            var sentAt = DateTime.UtcNow.AddDays(-daysAgo);
            var received = status == StockTransferStatus.Received;
            var transfer = new StockTransfer
            {
                Id = Guid.NewGuid(), FromWarehouseId = WarehouseIds.Main, ToWarehouseId = cairoId,
                Status = status, Reason = reason, DispatchedById = actorId, DispatchedAt = sentAt,
                ReceivedById = received ? actorId : null, ReceivedAt = received ? sentAt.AddDays(1) : null,
                Lines = productIds.Select(id => new StockTransferLine { Id = Guid.NewGuid(), ProductId = id, Quantity = 15 }).ToList()
            };

            foreach (var line in transfer.Lines)
            {
                if (!await stock.TryApplyAsync(new StockChange(WarehouseIds.Main, line.ProductId, -line.Quantity,
                        StockMovementType.TransferOut, actorId, transfer.Id, reason), ct))
                    throw new InvalidOperationException("The demo data has too little stock for its transfers.");
                if (received)
                    await stock.TryApplyAsync(new StockChange(cairoId, line.ProductId, line.Quantity,
                        StockMovementType.TransferIn, actorId, transfer.Id, reason), ct);
            }
            db.StockTransfers.Add(transfer);
        }
    }

    private static async Task AddDraftInvoicesAsync(
        AppDbContext db, FinanceSettings finance, DateOnly today, CancellationToken ct)
    {
        var showroomIds = await db.Showrooms.IgnoreQueryFilters([QueryFilters.Showroom])
            .OrderBy(s => s.TaxId).Select(s => s.Id).Take(3).ToListAsync(ct);
        foreach (var showroomId in showroomIds)
            db.Invoices.Add(InvoiceFactory.CreateDraft(showroomId, today, today.AddDays(finance.DefaultDueDays),
                [new InvoiceLineInput(null, "Installation", 1, 1_200m, finance.DefaultTaxRate)]));
    }

    /// 019 is not a mobile prefix in Egypt: nobody can own a demo number.
    private static string Phone(Random rng) => $"019{rng.Next(10_000_000, 99_999_999)}";
}
