using System.Text;
using DealRadar.Api.Data;
using DealRadar.Api.Models;
using DealRadar.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DealRadar.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class MasterProductsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly SmartPriceScraperService _scraper;
    private readonly TelegramNotificationService _telegram;

    public MasterProductsController(
        AppDbContext db,
        SmartPriceScraperService scraper,
        TelegramNotificationService telegram)
    {
        _db = db;
        _scraper = scraper;
        _telegram = telegram;
    }

    // 1. GET: api/MasterProducts
    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        var products = await _db.MasterProducts
            .Include(p => p.Links)
            .OrderByDescending(p => p.Id)
            .ToListAsync();

        return Ok(products);
    }

    // 2. POST: api/MasterProducts (Add Master Product + Website Links)
    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] CreateMasterProductDto dto,
        [FromServices] IHttpClientFactory httpClientFactory)
    {
        var product = new MasterProduct
        {
            ProductName = dto.ProductName,
            Category = dto.Category,
            TargetPrice = dto.TargetPrice,
            MovementType = string.IsNullOrWhiteSpace(dto.MovementType) ? "Fast Move" : dto.MovementType,
            IsActive = true
        };

        foreach (var linkDto in dto.Links)
        {
            var cleanUrl = linkDto.ProductUrl.Trim();
            var website = !string.IsNullOrWhiteSpace(linkDto.WebsiteName) && linkDto.WebsiteName != "Unknown"
                ? linkDto.WebsiteName
                : await DetectWebsiteAsync(cleanUrl, httpClientFactory);

            product.Links.Add(new ProductLink
            {
                WebsiteName = website,
                ProductUrl = cleanUrl,
                AffiliateUrl = !string.IsNullOrWhiteSpace(linkDto.AffiliateUrl) ? linkDto.AffiliateUrl.Trim() : null
            });
        }

        _db.MasterProducts.Add(product);
        await _db.SaveChangesAsync();

        return Ok(product);
    }

    // 3. POST: api/MasterProducts/{id}/check-prices
    [HttpPost("{id:int}/check-prices")]
    public async Task<IActionResult> CheckProductPricesNow(
        int id,
        [FromServices] IConfiguration config,
        [FromServices] IHttpClientFactory httpClientFactory,
        [FromServices] IWebHostEnvironment env)
    {
        var product = await _db.MasterProducts
            .Include(p => p.Links)
            .FirstOrDefaultAsync(p => p.Id == id);

        if (product == null)
            return NotFound(new { message = "MasterProduct not found" });

        // LIVE SERVER MODE (MonsterASP): Trigger GitHub Actions on "master" branch instead of crashing 256MB RAM!
        if (!env.IsDevelopment())
        {
            string? githubToken = config["GitHub:PatToken"];
            string? githubRepo = config["GitHub:Repo"]; // e.g., "Hitendrasinh910/deal-radar"

            if (!string.IsNullOrWhiteSpace(githubToken) && !string.IsNullOrWhiteSpace(githubRepo))
            {
                using var client = httpClientFactory.CreateClient();
                client.DefaultRequestHeaders.UserAgent.ParseAdd("DealRadar-API");
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", githubToken);
                client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

                var dispatchUrl = $"https://api.github.com/repos/{githubRepo}/actions/workflows/price-monitor.yml/dispatches";

                // Uses "master" branch to match your repository!
                var jsonBody = $"{{\"ref\":\"master\",\"inputs\":{{\"productId\":\"{id}\"}}}}";
                var payload = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                var response = await client.PostAsync(dispatchUrl, payload);
                if (!response.IsSuccessStatusCode)
                {
                    var fallbackPayload = new StringContent("{\"ref\":\"master\"}", Encoding.UTF8, "application/json");
                    await client.PostAsync(dispatchUrl, fallbackPayload);
                }

                return Ok(new
                {
                    product.ProductName,
                    product.TargetPrice,
                    triggeredCloudScan = true,
                    message = "Cloud price scan triggered on GitHub Actions! Refresh in ~45 seconds to see live prices.",
                    results = new List<object>()
                });
            }

            return Ok(new
            {
                product.ProductName,
                product.TargetPrice,
                triggeredCloudScan = false,
                message = "Saved! Prices will update on the next 10-minute GitHub Actions scan.",
                results = new List<object>()
            });
        }

        // LOCAL PC MODE (Development): Run Playwright directly on your machine
        var checkResults = new List<object>();

        foreach (var link in product.Links)
        {
            var res = await _scraper.FetchPriceAsync(link.WebsiteName, link.ProductUrl);
            bool alertSent = false;

            link.LastCheckedAt = DateTime.UtcNow;
            link.IsInStock = res.IsInStock;

            if (res.IsSuccess && res.IsInStock && res.EffectivePrice.HasValue)
            {
                decimal effectivePrice = res.EffectivePrice.Value;
                var margin = DealMarginCalculator.Evaluate(product.TargetPrice, effectivePrice);

                link.CurrentPrice = res.ListedPrice;
                link.CouponDiscount = res.CouponDiscount;
                link.MaxCardDiscount = res.MaxCardDiscount;
                link.EffectivePrice = effectivePrice;
                link.CardOfferSummary = string.Join(" | ", res.CardOffers.Take(3).Select(c => $"{c.BankName}: -₹{c.DiscountAmount:N0}"));

                link.MarginAmount = margin.MarginAmount;
                link.MarginPercentage = margin.MarginPercentage;
                link.DealTag = margin.DealTag;

                _db.PriceHistories.Add(new PriceHistory
                {
                    ProductLinkId = link.Id,
                    Price = effectivePrice,
                    RecordedAt = DateTime.UtcNow
                });

                if (margin.ShouldTriggerAlert)
                {
                    alertSent = await _telegram.SendDealAlertAsync(product, link, res, margin);
                    if (alertSent) link.LastAlertedPrice = effectivePrice;
                }
            }

            checkResults.Add(new
            {
                website = link.WebsiteName,
                movementType = product.MovementType,
                listedPrice = res.ListedPrice,
                couponDiscount = res.CouponDiscount,
                maxCardDiscount = res.MaxCardDiscount,
                effectivePrice = res.EffectivePrice,
                targetPrice = product.TargetPrice,
                marginAmount = link.MarginAmount,
                marginPercentage = link.MarginPercentage,
                dealTag = link.DealTag,
                cardOffers = res.CardOffers,
                telegramSent = alertSent,
                error = res.ErrorMessage
            });
        }

        await _db.SaveChangesAsync();
        return Ok(new { product.ProductName, product.TargetPrice, results = checkResults });
    }

    // 4. DELETE: api/MasterProducts/{id}
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var product = await _db.MasterProducts.FindAsync(id);
        if (product == null) return NotFound();

        _db.MasterProducts.Remove(product);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> GetById(int id)
    {
        var product = await _db.MasterProducts
            .Include(p => p.Links)
            .FirstOrDefaultAsync(p => p.Id == id);

        if (product == null) return NotFound();

        return Ok(product);
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(
        int id,
        [FromBody] CreateMasterProductDto dto,
        [FromServices] IHttpClientFactory httpClientFactory)
    {
        var product = await _db.MasterProducts
            .Include(p => p.Links)
            .FirstOrDefaultAsync(p => p.Id == id);

        if (product == null) return NotFound();

        product.ProductName = dto.ProductName;
        product.Category = dto.Category;
        product.TargetPrice = dto.TargetPrice;
        product.MovementType = string.IsNullOrWhiteSpace(dto.MovementType) ? "Fast Move" : dto.MovementType;

        _db.ProductLinks.RemoveRange(product.Links);

        var newLinks = new List<ProductLink>();
        foreach (var linkDto in dto.Links)
        {
            var cleanUrl = linkDto.ProductUrl.Trim();
            var website = !string.IsNullOrWhiteSpace(linkDto.WebsiteName) && linkDto.WebsiteName != "Unknown"
                ? linkDto.WebsiteName
                : await DetectWebsiteAsync(cleanUrl, httpClientFactory);

            newLinks.Add(new ProductLink
            {
                WebsiteName = website,
                ProductUrl = cleanUrl,
                AffiliateUrl = !string.IsNullOrWhiteSpace(linkDto.AffiliateUrl) ? linkDto.AffiliateUrl.Trim() : null,
                MasterProductId = id
            });
        }
        product.Links = newLinks;

        await _db.SaveChangesAsync();
        return Ok(product);
    }

    private async Task<string> DetectWebsiteAsync(string url, IHttpClientFactory httpClientFactory)
    {
        // 1. Check direct domain & known store-specific shorteners first
        var detected = DetectWebsiteFromUrlString(url);
        if (detected != "Unknown")
            return detected;

        // 2. If it's a generic affiliate shortener (bitli.in, bit.ly, extp.in, clnk.in, etc.),
        // follow the HTTP redirect header in <300ms to see which store it lands on!
        try
        {
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

            var finalUrl = response.RequestMessage?.RequestUri?.ToString();
            if (!string.IsNullOrWhiteSpace(finalUrl))
            {
                var resolvedStore = DetectWebsiteFromUrlString(finalUrl);
                if (resolvedStore != "Unknown")
                    return resolvedStore;
            }
        }
        catch
        {
            // Ignore redirect errors during quick check; scraper will resolve via Playwright later
        }

        return "Unknown";
    }

    private static string DetectWebsiteFromUrlString(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "Unknown";
        var lower = url.ToLowerInvariant();

        // Amazon + Amazon Affiliate shorteners
        if (lower.Contains("amazon.") || lower.Contains("amzn.in") || lower.Contains("amzn.to") || lower.Contains("a.co"))
            return "Amazon";

        // Flipkart + Flipkart Affiliate shorteners (fktr.in, fkrt.it, fkrt.cc, fkrt.co, dl.flipkart.com)
        if (lower.Contains("flipkart.") || lower.Contains("fkrt.") || lower.Contains("fktr.in") || lower.Contains("fktr."))
            return "Flipkart";

        if (lower.Contains("reliancedigital.")) return "RelianceDigital";
        if (lower.Contains("myntra.") || lower.Contains("myntr.it") || lower.Contains("myntr.in")) return "Myntra";
        if (lower.Contains("bigbasket.")) return "BigBasket";
        if (lower.Contains("swiggy.")) return "SwiggyInstamart";
        if (lower.Contains("croma.")) return "Croma";
        if (lower.Contains("vijaysales.")) return "VijaySales";
        if (lower.Contains("jiomart.")) return "JioMart";
        if (lower.Contains("tataneu.") || lower.Contains("tatacliq.")) return "TataNeu";
        if (lower.Contains("ajio.") || lower.Contains("ajiio.in")) return "Ajio";

        return "Unknown";
    }
}