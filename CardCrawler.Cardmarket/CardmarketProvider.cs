using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Web;

using CardCrawler.Browser;
using CardCrawler.Cardmarket.Models;
using CardCrawler.Core;
using CardCrawler.Core.Models;
using CardCrawler.Core.Services;

using HtmlAgilityPack;

namespace CardCrawler.Cardmarket {
    public class CardMarketProvider : BaseCardProvider {
        public const string BaseUrl = "https://www.cardmarket.com";
        public const string CardUrl = BaseUrl + "/en/Magic/Cards/";
        public const string SearchUrl = BaseUrl + "/en/Magic/AdvancedSearch?doSubmit=1&cardName=";

        private readonly string[] Parameters =
        [
            "sellerCountry=1,2,3,33,35,5,6,8,9,11,12,7,14,15,37,16,17,21,18,19,20,22,23,24,25,26,27,29,31,30,10,28",
            "minCondition=4",
            "language=1,3"
        ];

        public override string SourceName => "Cardmarket";

        public CardMarketProvider() : base("cardmarket_prices.json") {
        }

        public override async Task<bool> CheckConnection() {
            if (await base.CheckConnection()) {
                return true;
            }
            try {
                string? html = await Edge.GetPageContent("https://www.cardmarket.com");
                return !string.IsNullOrWhiteSpace(html);
            } catch {
                return false;
            }
        }

        public override async Task UpdateLocalCardData() {
            string dir = Directory.GetCurrentDirectory();
            string[] candidateDirs =
            [
                dir,
                Path.Combine(dir, "Data"),
                AppDomain.CurrentDomain.BaseDirectory
            ];

            string? sourceDir = candidateDirs.FirstOrDefault(d =>
                File.Exists(Path.Combine(d, "products_singles_1.json")) &&
                File.Exists(Path.Combine(d, "price_guide_1.json")));

            if (sourceDir == null) {
                Console.WriteLine($"Could not find products_singles_1.json and price_guide_1.json in {dir} or Data/.");
                return;
            }

            string productsFile = Path.Combine(sourceDir, "products_singles_1.json");
            string priceFile = Path.Combine(sourceDir, "price_guide_1.json");

            JsonSerializerOptions jOptions = new() { PropertyNameCaseInsensitive = true };

            Console.WriteLine("Reading products...");
            string productsJson = await File.ReadAllTextAsync(productsFile);
            CardMarketProductResponse? productData = JsonSerializer.Deserialize<CardMarketProductResponse>(productsJson, jOptions);

            Console.WriteLine("Reading prices...");
            string pricesJson = await File.ReadAllTextAsync(priceFile);
            CardMarketPriceResponse? priceData = JsonSerializer.Deserialize<CardMarketPriceResponse>(pricesJson, jOptions);

            if (productData?.Products == null || priceData?.PriceGuides == null) {
                Console.WriteLine("Failed to parse Cardmarket data.");
                return;
            }

            Dictionary<int, CardMarketPriceGuide> priceLookup = priceData.PriceGuides
                .GroupBy(p => p.IdProduct)
                .ToDictionary(g => g.Key, g => g.First());
            List<CachedCard> cards = [];

            HashSet<int> excludedExpansions = [110, 373, 258, 296];

            foreach (CardMarketProduct product in productData.Products) {
                if (string.IsNullOrWhiteSpace(product.Name)) {
                    continue;
                }

                if (product.IdExpansion.HasValue && excludedExpansions.Contains(product.IdExpansion.Value)) {
                    continue;
                }

                if (priceLookup.TryGetValue(product.IdProduct, out CardMarketPriceGuide? priceGuide)) {
                    cards.Add(new CachedCard(product.IdProduct.ToString(), product.Name.Trim(), priceGuide.BestPrice()));
                }
            }

            await File.WriteAllTextAsync(_cacheFile, JsonSerializer.Serialize(cards));
            string outputDir = Path.GetDirectoryName(_cacheFile) ?? dir;
            string jsFile = Path.Combine(outputDir, "cardmarket_prices.js");
            IEnumerable<object[]> compactList = cards
                .Where(c => !string.IsNullOrWhiteSpace(c.Name) && c.Price.HasValue && c.Price.Value > 0)
                .GroupBy(c => c.Name.Trim().ToLowerInvariant())
                .Select(g => new object[] { g.First().Name.Trim(), g.Min(c => c.Price!.Value) });

            string timestamp = DateTime.Now.ToString("dd.MM.yyyy HH:mm");
            if (!string.IsNullOrWhiteSpace(priceData.CreatedAt) && DateTime.TryParse(priceData.CreatedAt, out DateTime parsedPriceDate)) {
                timestamp = parsedPriceDate.ToString("dd.MM.yyyy HH:mm");
            } else if (!string.IsNullOrWhiteSpace(productData.CreatedAt) && DateTime.TryParse(productData.CreatedAt, out DateTime parsedProductDate)) {
                timestamp = parsedProductDate.ToString("dd.MM.yyyy HH:mm");
            }

            Console.WriteLine("Fetching current Commander banlist...");
            (List<string> bannedCards, DateTime? banlistUpdatedAt) = await CommanderBanlistService.FetchBannedCardsWithTimestampAsync(sourceDir);
            string banlistBlock = "";
            if (bannedCards.Count > 0) {
                await CommanderBanlistService.SaveBanlistJsonAsync(outputDir, bannedCards);
                string banlistTimestamp = (banlistUpdatedAt ?? DateTime.Now).ToString("dd.MM.yyyy HH:mm");
                banlistBlock = $"window.COMMANDER_BANLIST_UPDATED_AT=\"{banlistTimestamp}\";\nwindow.COMMANDER_BANLIST={JsonSerializer.Serialize(bannedCards)};\n";
                Console.WriteLine($"Included {bannedCards.Count} banned Commander cards.");
            } else {
                Console.WriteLine("Warning: No Commander banlist could be fetched; index.html will use its built-in fallback.");
            }

            string jsContent = $"window.CARDMARKET_UPDATED_AT=\"{timestamp}\";\n{banlistBlock}window.CARDMARKET_PRICES=" + JsonSerializer.Serialize(compactList) + ";";
            await File.WriteAllTextAsync(jsFile, jsContent);

            string docsDir = Path.Combine(dir, "docs");
            if (Directory.Exists(docsDir) && File.Exists(Path.Combine(docsDir, "index.html"))) {
                string docsJsFile = Path.Combine(docsDir, "cardmarket_prices.js");
                await File.WriteAllTextAsync(docsJsFile, jsContent);
                Console.WriteLine($"Updated {docsJsFile}");
            }

            Console.WriteLine($"Merged {cards.Count} cards to {_cacheFile} and compact cardmarket_prices.js (Timestamp: {timestamp})");
        }

        public override async Task<CardData?> GetCardData(string cardName) {
            CardData card = new(cardName);
            string urlName = Utilities.UrlEncodeCardName(card.Name);

            // Fast local lookup
            string key = cardName.ToLowerInvariant().Trim();
            if (_pricesByName.TryGetValue(key, out decimal? cachedPrice)) {
                Debug.WriteLine($"_pricesByName:{key} > {cachedPrice}");
                return new CardData(cardName) {
                    PriceTrend = cachedPrice,
                    Url = $"{CardUrl}{urlName}"
                };
            }

            Debug.WriteLine($"Search by URL...{urlName}");
            string url = $"{CardUrl}{urlName}?{string.Join("&", Parameters)}";
            string? html = await Edge.GetPageContent(url);

            if (!string.IsNullOrWhiteSpace(html) && ParseCardPage(html) is CardData foundCard) {
                foundCard.UrlName = urlName;
                return foundCard;
            }

            Debug.WriteLine($"Search by Name...{card.Name}");
            if (await SearchByCardNameAsync(cardName) is CardData namedCard) {
                Debug.WriteLine($"Changed to: {namedCard.UrlName}...");
                url = $"{CardUrl}{namedCard.UrlName}?{string.Join("&", Parameters)}";
                html = await Edge.GetPageContent(url);
                if (html != null) {
                    return ParseCardPage(html);
                }
            }

            return null;
        }

        private static async Task<CardData?> SearchByCardNameAsync(string cardName) {
            string name = HttpUtility.UrlEncode(cardName);
            string url = $"{SearchUrl}{name}";
            string? html = await Edge.GetPageContent(url);

            if (string.IsNullOrWhiteSpace(html)) {
                return null;
            }

            HtmlDocument htmlDoc = new();
            htmlDoc.LoadHtml(html);

            HtmlNode? resultNode = htmlDoc.DocumentNode.SelectSingleNode("/html/body/main/section/div[2]/div[1]/div[2]/div[1]/div[1]/h2/a");
            if (resultNode != null) {
                string? urlName = resultNode.Attributes["href"]?.Value?.Split('/').Last();
                if (string.IsNullOrWhiteSpace(urlName)) {
                    return null;
                }
                return new CardData(cardName) { UrlName = urlName };
            }

            return null;
        }

        private static CardData? ParseCardPage(string html) {
            HtmlDocument doc = new();
            doc.LoadHtml(html);

            // Kartentitel
            HtmlNode? titleNode = doc.DocumentNode.SelectSingleNode("/html/body/main/div[2]/div/h1/text()");
            if (titleNode == null) {
                return null;
            }

            string title = titleNode.InnerText.Trim();
            if (title.Contains("404")) {
                return null;
            }

            Debug.WriteLine($"Card: {title}");

            CardData card = new(title);

            HtmlNode? trendNode = doc.DocumentNode.SelectSingleNode("//*[@id=\"info\"]/div/dl/dd[4]/span");
            if (trendNode != null &&
                decimal.TryParse(trendNode.InnerText.Replace("€", "").Trim().Replace(",", "."),
                                 NumberStyles.Any,
                                 CultureInfo.InvariantCulture,
                                 out decimal trend)) {
                card.PriceTrend = trend;
            }

            return card;
        }

    }
}
