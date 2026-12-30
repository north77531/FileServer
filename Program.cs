var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient("twse", client =>
{
    client.BaseAddress = new Uri("https://mis.twse.com.tw");
    client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
    client.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddHttpClient("finmind", client =>
{
    client.BaseAddress = new Uri("https://api.finmindtrade.com");
    client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddHttpClient("goodinfo", client =>
{
    client.BaseAddress = new Uri("https://goodinfo.tw");
    client.DefaultRequestHeaders.Add("User-Agent",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
    client.DefaultRequestHeaders.Add("Accept-Language", "zh-TW,zh;q=0.9");
    client.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.AddHttpClient("mops", client =>
{
    client.BaseAddress = new Uri("https://mops.twse.com.tw");
    client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddHttpClient();
AuthModule.AddServices(builder);

// 頁面 HTML（例如工作紀錄整份表格＋內嵌 JSON）壓縮後傳輸，大幅減少下載量
builder.Services.AddResponseCompression(o => o.EnableForHttps = true);

var app = builder.Build();

app.UseResponseCompression();

// 必須在所有路由之前：未登入一律導向登入頁
AuthModule.UseAuth(app);

StocksModule.MapRoutes(app);
PassbookCheck.MapRoutes(app);
BrokerStatementImport.MapRoutes(app);
PledgeModule.MapRoutes(app);
DividendPlanModule.MapRoutes(app);
TotalReturnModule.MapRoutes(app);
FinancialEpsModule.MapRoutes(app);
PledgeStatementImport.MapRoutes(app);
PledgeAppRepayImport.MapRoutes(app);
DebtModule.MapRoutes(app);
HouseModule.MapRoutes(app);
CarModule.MapRoutes(app);
WorkLogModule.MapRoutes(app);
LifeModule.MapRoutes(app);
SubscriptionModule.MapRoutes(app);
IncomeTaxModule.MapRoutes(app);
RetirementModule.MapRoutes(app);
ExportModule.MapRoutes(app);
StampCardModule.MapRoutes(app);
WhyKidsModule.MapRoutes(app);

// 首頁 → 導向股票庫存
app.MapGet("/", ctx =>
{
    ctx.Response.Redirect("/stocks");
    return Task.CompletedTask;
});

app.Run();
