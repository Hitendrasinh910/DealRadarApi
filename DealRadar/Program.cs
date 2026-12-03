using DealRadar.Api.Data;
using DealRadar.Api.Models;
using DealRadar.Api.Services;
using DealRadar.Api.Workers;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// 1. Register SQL Server DbContext
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));

// 2. Register Scraper (Singleton), HttpClient, and Telegram Service
builder.Services.AddSingleton<SmartPriceScraperService>();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient<TelegramNotificationService>();

// 3. ONLY run Background Worker locally if explicitly enabled (saves MonsterASP 256MB RAM!)
if (builder.Configuration.GetValue<bool>("RunBackgroundWorker") && !args.Contains("--cron-scan"))
{
    builder.Services.AddHostedService<PriceMonitorWorker>();
}

// 4. Enable CORS for BOTH localhost AND your live Vercel mobile/desktop URLs
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod());
});

builder.Services.AddMemoryCache();

var app = builder.Build();

// =========================================================================
// MODE 1: GITHUB ACTIONS 10-MINUTE CRON RUNNER (Runs once and exits cleanly)
// =========================================================================
if (args.Contains("--cron-scan"))
{
    var scraper = app.Services.GetRequiredService<SmartPriceScraperService>();
    var logger = app.Services.GetRequiredService<ILogger<Program>>();

    // Check if a single MasterProduct ID was requested from the Angular Dashboard
    int.TryParse(Environment.GetEnvironmentVariable("TARGET_PRODUCT_ID"), out int targetProductId);

    logger.LogInformation("GitHub Actions Cron Scan started at {Time} (TargetProductId: {TargetId})",
        DateTime.UtcNow, targetProductId);

    // 1. Fetch only the active link IDs upfront
    List<int> activeLinkIds;
    using (var initScope = app.Services.CreateScope())
    {
        var initDb = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var query = initDb.ProductLinks
            .Where(l => l.MasterProduct != null && l.MasterProduct.IsActive);

        if (targetProductId > 0)
        {
            query = query.Where(l => l.MasterProductId == targetProductId);
        }

        activeLinkIds = await query.Select(l => l.Id).ToListAsync();
    }

    // 2. Process each link in its own isolated DbContext scope
    foreach (var linkId in activeLinkIds)
    {
        try
        {
            using var linkScope = app.Services.CreateScope();
            var db = linkScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var telegram = linkScope.ServiceProvider.GetRequiredService<TelegramNotificationService>();

            var link = await db.ProductLinks
                .Include(l => l.MasterProduct)
                .FirstOrDefaultAsync(l => l.Id == linkId);

            // Skip safely if deleted or deactivated while the scan was running
            if (link == null || link.MasterProduct == null || !link.MasterProduct.IsActive)
                continue;

            var result = await scraper.FetchPriceAsync(link.WebsiteName, link.ProductUrl);
            link.LastCheckedAt = DateTime.UtcNow;
            link.IsInStock = result.IsInStock;

            if (result.IsSuccess && result.IsInStock && result.EffectivePrice.HasValue)
            {
                decimal effectivePrice = result.EffectivePrice.Value;
                var margin = DealMarginCalculator.Evaluate(link.MasterProduct.TargetPrice, effectivePrice);

                link.CurrentPrice = result.ListedPrice;
                link.CouponDiscount = result.CouponDiscount;
                link.MaxCardDiscount = result.MaxCardDiscount;
                link.EffectivePrice = effectivePrice;
                link.CardOfferSummary = string.Join(" | ",
                    result.CardOffers.Take(3).Select(c => $"{c.BankName}: -₹{c.DiscountAmount:N0}"));
                link.MarginAmount = margin.MarginAmount;
                link.MarginPercentage = margin.MarginPercentage;
                link.DealTag = margin.DealTag;

                db.PriceHistories.Add(new PriceHistory
                {
                    ProductLinkId = link.Id,
                    Price = effectivePrice,
                    RecordedAt = DateTime.UtcNow
                });

                if (margin.ShouldTriggerAlert)
                {
                    // 1-Hour Logic
                    bool isNewDrop = !link.LastAlertedPrice.HasValue || effectivePrice < link.LastAlertedPrice.Value;
                    //bool isOneHourPassed = !link.LastAlertedAt.HasValue || DateTime.UtcNow >= link.LastAlertedAt.Value.AddHours(1);
                    bool isTwentyFiveMinutesPassed =
                        !link.LastAlertedAt.HasValue ||
                        DateTime.UtcNow >= link.LastAlertedAt.Value.AddMinutes(25);
                    if (isNewDrop || isTwentyFiveMinutesPassed)
                    {
                        bool sent = await telegram.SendDealAlertAsync(link.MasterProduct, link, result, margin);
                        if (sent)
                        {
                            link.LastAlertedPrice = effectivePrice;
                            link.LastAlertedAt = DateTime.UtcNow;
                        }
                    }
                }
                else
                {
                    link.LastAlertedPrice = null;
                    link.LastAlertedAt = null;
                }
            }
            else
            {
                logger.LogWarning("Scrape failed for Link ID {Id} ({Store} - {Url}): {Error}",
                    link.Id, link.WebsiteName, link.ProductUrl, result.ErrorMessage ?? "Out of stock");
            }

            await db.SaveChangesAsync();
            await Task.Delay(Random.Shared.Next(3000, 6000));
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning("Link ID {Id} was modified or deleted during scan. Skipping.", linkId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error scraping Link ID {Id}", linkId);
        }
    }

    await scraper.DisposeAsync();
    logger.LogInformation("GitHub Actions Cron Scan completed. Exiting cleanly.");
    Environment.Exit(0);
}

// =========================================================================
// MODE 2: NORMAL WEB API SERVER (MonsterASP.NET)
// =========================================================================
app.UseSwagger();
app.UseSwaggerUI();

app.UseHttpsRedirection();
app.UseCors("AllowAll");
app.UseAuthorization();
app.MapControllers();

app.Run();