using Besm6.Runtime.Configuration;
using Microsoft.Playwright;
using System.Text;
using System.Text.Json;

var output = Path.Combine(RepositoryPaths.TestsRunDirectory, "web-ui-checks");
Directory.CreateDirectory(output);
using var playwright = await Playwright.CreateAsync();
await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
var results = new List<object>();
var errors = new List<string>();
var layouts = new List<JsonElement>();
int failures = 0;
string root = (Environment.GetEnvironmentVariable("BESM6_WEB_URL") ?? "http://127.0.0.1:8080").TrimEnd('/');
// An override preserves direct ASP.NET Core development without nginx.
string? directSimulator = Environment.GetEnvironmentVariable("BESM6_WEB_SIMULATOR_URL");
string simulatorUrl = directSimulator ?? root + "/simulator/";
const string tiny = "*assem\natx 1234\nstop\n*end file\n";
const string loop = "*assem\nuj 1000\n*end file\n";
static ulong Asm(string text) => new Besm6.Assembler.Assembly.MadlenAssembler()
    .AssembleWord(text.Contains(',') ? text : text + ", atx");
static string Raw(IEnumerable<ulong> words, int address = 512) => "*trans-main:" + Convert.ToString(address, 8) + "\n"
    + string.Join('\n', words.Select(w => "`" + Convert.ToString((long)w, 8).PadLeft(16, '0'))) + "\n*end file\n";
static ulong[] Bytes(string text)
{
    var bytes = Encoding.Latin1.GetBytes(text + '\0');
    return Enumerable.Range(0, (bytes.Length + 5) / 6).Select(i =>
    {
        ulong word = 0;
        for (int j = 0; j < 6; j++) word = (word << 8) | (i * 6 + j < bytes.Length ? bytes[i * 6 + j] : 0UL);
        return word;
    }).ToArray();
}

async Task<IPage> Open(IBrowserContext context)
{
    var page = await context.NewPageAsync();
    page.SetDefaultTimeout(20000);
    page.PageError += (_, message) => errors.Add(message);
    await page.AddInitScriptAsync("""
    window.__sockets=[]; window.__events=[]; const NativeWebSocket=window.WebSocket;
    window.WebSocket=class extends NativeWebSocket {
      constructor(...args) {
        super(...args); window.__sockets.push(this);
        this.addEventListener('message', e => {
          if (typeof e.data !== 'string') return;
          for (const part of e.data.split(String.fromCharCode(30)).filter(Boolean)) {
            const frame=JSON.parse(part);
            if(frame.target === 'sessionReady') window.__sessionId = frame.arguments[0];
            if(frame.target === 'workerEvent') {window.__events.push({...frame.arguments[0],at:performance.now()}); if(window.__events.length>1000)window.__events.shift();}
          }
        });
      }
    };
    """);
    await page.GotoAsync(simulatorUrl);
    try { await page.WaitForFunctionAsync("document.getElementById('connection').dataset.state === 'Connected'"); }
    catch
    {
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, "connection-failure.png"), FullPage = true });
        Console.WriteLine("CONNECTION " + await page.EvaluateAsync<string>("JSON.stringify({text:document.getElementById('connection').textContent,language:document.documentElement.lang,error:document.getElementById('error').textContent})"));
        Console.WriteLine("ERRORS " + JsonSerializer.Serialize(errors));
        throw;
    }
    return page;
}
async Task Upload(IPage page, string text = tiny, string name = "smoke.dub")
{
    await page.WaitForFunctionAsync("!document.getElementById('file').disabled");
    await page.Locator("#file").SetInputFilesAsync(new FilePayload { Name = name, MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(text) });
    await page.WaitForFunctionAsync("name => document.getElementById('fileName').textContent === name", name);
}
async Task SelectScenario(IPage page, string id)
{
    await page.SelectOptionAsync("#scenarioSelect", id);
    await page.WaitForFunctionAsync("id => document.getElementById('scenarioSelect').value === id", id);
}
async Task SelectProfile(IPage page, string id)
{
    await SelectScenario(page, "advanced");
    await page.WaitForFunctionAsync("() => !document.getElementById('machineModel').disabled");
    await page.SelectOptionAsync("#machineModel", id);
    await page.WaitForFunctionAsync("id => document.getElementById('machineModel').value === id && document.getElementById('scenarioSelect').value === 'advanced'", id);
}
Task Status(IPage page, string state) => page.WaitForFunctionAsync("state => document.getElementById('status').textContent === state", state);
async Task<string> GuestOutput(IPage page) => await page.Locator("#printOutput").TextContentAsync()
    + "\n" + await page.Locator("#terminalOutput").TextContentAsync();
async Task Check(string name, Func<IPage, IBrowserContext, Task> action)
{
    if (args.Length > 0 && !args.Contains(name)) return;
    await using var context = await browser.NewContextAsync(new() { Locale = "en-US", ViewportSize = new() { Width = 1440, Height = 900 } });
    var page = await Open(context);
    try { await action(page, context); results.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); }
    catch (Exception ex)
    {
        failures++;
        var state = page.IsClosed ? "Page closed" : await page.EvaluateAsync<string>("JSON.stringify({status:document.getElementById('status').textContent,error:document.getElementById('error').textContent,connection:document.getElementById('connection').textContent})");
        results.Add(new { name, passed = false, error = ex.ToString(), state });
        if (!page.IsClosed) Console.WriteLine("DIAGNOSTICS " + await page.EvaluateAsync<string>("JSON.stringify({count:document.getElementById('instructionCount').textContent,events:window.__events.filter(e=>e.type!=='memory').slice(-10)})"));
        Console.WriteLine("FAIL " + name + " " + state + " " + ex.Message.Split('\n')[0]);
        if (!page.IsClosed) await page.ScreenshotAsync(new() { Path = Path.Combine(output, name + "-failure.png"), FullPage = true });
    }
}

if ((args.Length == 0 && directSimulator is null) || args.Contains("landing"))
{
    await using var context = await browser.NewContextAsync(new() { Locale = "en-US" });
    var page = await context.NewPageAsync();
    page.PageError += (_, message) => errors.Add(message);
    try
    {
        var response = await page.GotoAsync(root + "/");
        if (response?.Status != 200) throw new Exception("Landing did not return HTTP 200");
        if (await page.Locator("html").GetAttributeAsync("lang") != "ru") throw new Exception("Landing language is not Russian");
        if (await page.Locator("h1").CountAsync() != 1) throw new Exception("Expected one page heading");
        foreach (int width in new[] { 1440, 1024, 768, 390, 320 })
        {
            await page.SetViewportSizeAsync(width, 900);
            // Scroll lazy images into view before checking their decoded dimensions.
            foreach (var picture in await page.Locator("img").AllAsync())
            {
                await picture.ScrollIntoViewIfNeededAsync();
                await picture.EvaluateAsync("e => e.decode()");
            }
            if (!await page.EvaluateAsync<bool>("[...document.images].every(i => i.complete && i.naturalWidth > 0 && i.alt.length > 0)"))
                throw new Exception("Landing has an unloaded or unlabeled image");
            if (await page.EvaluateAsync<int>("document.documentElement.scrollWidth") > width)
                throw new Exception("Landing overflows at " + width);
            await page.EvaluateAsync("scrollTo({top:0,behavior:'instant'})");
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, $"landing-{width}.png"), FullPage = true });
            if (width == 1440)
            {
                await page.ScreenshotAsync(new() { Path = Path.Combine(output, "landing-preview.png") });
                await page.Locator(".architecture-grid > article:last-child").ScreenshotAsync(new() { Path = Path.Combine(output, "landing-device.png") });
            }
        }
        foreach (var link in await page.Locator("a[href^='#']").AllAsync())
        {
            var target = await link.GetAttributeAsync("href");
            if (await page.Locator(target!).CountAsync() != 1) throw new Exception("Broken section link: " + target);
        }
        await page.Keyboard.PressAsync("Tab");
        if (!await page.EvaluateAsync<bool>("document.activeElement.classList.contains('skip-link')"))
            throw new Exception("Keyboard navigation does not start with the skip link");
        string axePath = Path.Combine(output, "axe.min.js");
        if (!File.Exists(axePath))
        {
            using var http = new HttpClient();
            await File.WriteAllTextAsync(axePath, await http.GetStringAsync("https://cdn.jsdelivr.net/npm/axe-core@4.10.3/axe.min.js"));
        }
        await page.AddScriptTagAsync(new() { Path = axePath });
        var violations = await page.EvaluateAsync<JsonElement>("async()=>{const result=await axe.run(document,{runOnly:{type:'tag',values:['wcag2a','wcag2aa','wcag21a','wcag21aa']}});return result.violations;}");
        await File.WriteAllTextAsync(Path.Combine(output, "landing-accessibility.json"), violations.ToString());
        if (violations.GetArrayLength() > 0) throw new Exception("Landing accessibility violations: " + violations);
        // The canonical redirect must retain the public port and query string.
        var redirect = await page.APIRequest.GetAsync(root + "/simulator?probe=1", new() { MaxRedirects = 0 });
        if (redirect.Status != 308 || redirect.Headers["location"] != "/simulator/?probe=1")
            throw new Exception("Simulator canonical redirect is incorrect");
        await page.Locator(".hero .button").ClickAsync();
        await page.WaitForURLAsync(root + "/simulator/");
        await page.WaitForFunctionAsync("document.getElementById('connection')?.textContent === 'Connected'");
        await page.Locator("nav a[href='/']").ClickAsync();
        await page.WaitForURLAsync(root + "/");
        results.Add(new { name = "landing", passed = true });
        Console.WriteLine("PASS landing");
    }
    catch (Exception ex)
    {
        failures++;
        results.Add(new { name = "landing", passed = false, error = ex.ToString() });
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, "landing-failure.png"), FullPage = true });
        Console.WriteLine("FAIL landing " + ex.Message);
    }
}

// This scenario deliberately uses only browser-visible state, so it also works
// against Linux containers or a remote host without access to session files.
await Check("deployment-smoke", async (first, _) =>
{
    if (!await first.EvaluateAsync<bool>("window.__sockets.some(s => s.readyState === WebSocket.OPEN && new URL(s.url).pathname === '/emulator')"))
        throw new Exception("SignalR is not using an open WebSocket");
    var media = await first.APIRequest.GetAsync(root + "/api/media");
    if (!media.Ok || (await media.JsonAsync())?.GetArrayLength() != 5) throw new Exception("Published tape images are missing");
    var template = await first.APIRequest.GetAsync(root + "/api/machine-template");
    if (!template.Ok) throw new Exception("Published machine template is missing");

    await using var otherContext = await browser.NewContextAsync(new() { Locale = "en-US" });
    var second = await Open(otherContext);
    if (await first.EvaluateAsync<string>("window.__sessionId") == await second.EvaluateAsync<string>("window.__sessionId"))
        throw new Exception("Two browsers share a session");
    await Upload(second);
    await second.CheckAsync("input[value=debug]");
    await second.ClickAsync("#run"); await Status(second, "Paused");
    await first.ClickAsync("#examplesTab");
    await first.WaitForFunctionAsync("[...document.getElementById('exampleSelect').options].some(o => o.value === 'fortran.dub')");
    await first.SelectOptionAsync("#exampleSelect", "fortran.dub");
    await first.WaitForFunctionAsync("document.getElementById('exampleSource').dataset.loaded === 'fortran.dub'");
    await first.ClickAsync("#exampleLoad");
    await first.CheckAsync("input[value=full]");
    await first.ClickAsync("#run"); await Status(first, "Completed");
    if (!(await GuestOutput(first)).Contains("HELLO, WORLD!", StringComparison.OrdinalIgnoreCase)) throw new Exception("Built-in Fortran example failed");
    if (await second.Locator("#status").InnerTextAsync() != "Paused") throw new Exception("First run changed the other session");
    await second.ClickAsync("#resume"); await Status(second, "Completed");
    if (!(await GuestOutput(first)).Contains("HELLO, WORLD!", StringComparison.OrdinalIgnoreCase)) throw new Exception("Second run changed the first output");
});

await Check("languages-and-guide", async (page, _) =>
{
    string[] order = await page.Locator("[role=tablist] [role=tab]").EvaluateAllAsync<string[]>("tabs => tabs.map(t => t.id)");
    if (!order.Take(3).SequenceEqual(new[] { "manualTab", "examplesTab", "printTab" })) throw new Exception("User guide and Examples must be the first tabs");
    if (!await page.Locator("#manualPane").IsVisibleAsync()) throw new Exception("The user guide is not the initial view");
    await page.Locator("#manualPane [data-language=en] [data-show-tab=examplesTab]").ClickAsync();
    await page.Locator("#examplesPane.show").WaitForAsync();
    await page.WaitForFunctionAsync("[...document.getElementById('exampleSelect').options].some(o => o.value === 'fortran.dub')");
    await page.SelectOptionAsync("#exampleSelect", "fortran.dub");
    await page.WaitForFunctionAsync("document.getElementById('exampleSource').dataset.loaded === 'fortran.dub'");
    await page.ClickAsync("#exampleLoad");
    await page.CheckAsync("input[value=full]"); await page.ClickAsync("#run"); await Status(page, "Completed");
    await page.ClickAsync("#printTab");
    if (!await page.Locator("#printPane").IsVisibleAsync()) throw new Exception("Printer did not open");
    string guest = await GuestOutput(page), source = await page.Locator("#exampleSource").TextContentAsync() ?? "";
    string session = await page.EvaluateAsync<string>("window.__sessionId");
    int sockets = await page.EvaluateAsync<int>("window.__sockets.length");
    await page.ClickAsync("#editorTab");
    await page.FillAsync("#sourceText", "Run\nConnected\nПример\n<not-markup>");
    await page.SelectOptionAsync("#languageSelect", "ru");
    if (await page.Locator("html").GetAttributeAsync("lang") != "ru" || await page.Locator("#run").InnerTextAsync() != "Пуск"
        || await page.Locator("#connection").InnerTextAsync() != "Подключено" || await page.Locator("#status").InnerTextAsync() != "Завершено")
        throw new Exception("Russian controls or dynamic status were not translated");
    if (!(await page.Locator("#instructionCount").InnerTextAsync()).Contains("команд")) throw new Exception("Instruction counter was not translated");
    if (await GuestOutput(page) != guest || await page.Locator("#exampleSource").TextContentAsync() != source
        || await page.Locator("#sourceText").InputValueAsync() != "Run\nConnected\nПример\n<not-markup>")
        throw new Exception("Changing language modified guest output or source");
    if (await page.EvaluateAsync<string>("window.__sessionId") != session || await page.EvaluateAsync<int>("window.__sockets.length") != sockets)
        throw new Exception("Changing language restarted the session");
    string guideAxePath = Path.Combine(output, "axe.min.js");
    if (!File.Exists(guideAxePath))
    {
        using var http = new HttpClient();
        await File.WriteAllTextAsync(guideAxePath, await http.GetStringAsync("https://cdn.jsdelivr.net/npm/axe-core@4.10.3/axe.min.js"));
    }
    foreach (string language in new[] { "ru", "en" })
    {
        await page.SelectOptionAsync("#languageSelect", language);
        await page.ClickAsync("#manualTab");
        await page.Locator("#manualPane.show.active").WaitForAsync();
        if (!await page.Locator($"#manualPane [data-language={language}]").IsVisibleAsync()) throw new Exception("Wrong guide language");
        foreach (int width in new[] { 1440, 768, 320 })
        {
            await page.SetViewportSizeAsync(width, 900);
            if (await page.EvaluateAsync<int>("document.documentElement.scrollWidth") > width) throw new Exception("Translated layout overflows: " + language + " " + width);
            await page.ScreenshotAsync(new() { Path = Path.Combine(output, $"guide-{language}-{width}.png"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
        }
        await page.AddScriptTagAsync(new() { Path = guideAxePath });
        var violations = await page.EvaluateAsync<JsonElement>("async()=>{const r=await axe.run(document,{runOnly:{type:'tag',values:['wcag2a','wcag2aa','wcag21a','wcag21aa']}});return r.violations;}");
        if (violations.GetArrayLength() > 0) throw new Exception("Guide accessibility: " + language + " " + violations);
    }
    await page.SelectOptionAsync("#languageSelect", "ru");
    await page.ReloadAsync();
    await page.WaitForFunctionAsync("document.getElementById('connection').dataset.state === 'Connected'");
    if (await page.Locator("#languageSelect").InputValueAsync() != "ru" || await page.Locator("html").GetAttributeAsync("lang") != "ru")
        throw new Exception("The language preference did not survive reload");
    await page.SelectOptionAsync("#languageSelect", "en");
    if (await page.Locator("#run").InnerTextAsync() != "Run") throw new Exception("English was not restored");
    await using var russianContext = await browser.NewContextAsync(new() { Locale = "ru-RU" });
    var russian = await Open(russianContext);
    if (await russian.Locator("html").GetAttributeAsync("lang") != "ru") throw new Exception("Browser language was not detected");
});

await Check("lamp-panel-racks", async (page, _) =>
{
    await Upload(page, Raw([Asm("xta 1003, atx 1004"), Asm("stop"), 0UL, 0x800000000001UL, 0UL]));
    await SelectProfile(page, "supervisor-functional");
    await page.CheckAsync("input[value=debug]"); await page.ClickAsync("#run"); await Status(page, "Paused");
    await page.ClickAsync("#panelTab");
    if (await page.Locator("#panelLayout").CountAsync() != 0) throw new Exception("Obsolete layout switch is still present");
    await page.ClickAsync("#step");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-register=A]')?.dataset.value==='800000000001'");
    await page.ClickAsync("#step");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-bank=write] .lamp-row[data-value=\"800000000001\"]')");
    var titles = await page.Locator(".lamp-racks .lamp-rack > h4").AllTextContentsAsync();
    if (!titles.SequenceEqual(new[] { "BRUS", "UU", "AU", "UVU" })) throw new Exception("Expected racks in BRUS, UU, AU, UVU order");
    if (!await page.EvaluateAsync<bool>("""
    (() => {
      const root=document.getElementById('lampPanel');
      const word=root.querySelector('[data-register="БРЗ[0]"]');
      const lamps=[...word.querySelectorAll('.register-lamp')];
      const centers=lamps.map(l => { const r=l.getBoundingClientRect(); return r.top+r.height/2; });
      const firstTitle=lamps[0].title;
      return word.closest('.lamp-rack').dataset.rack==='brus'
        && root.querySelector('[data-register=A]').closest('.lamp-rack').dataset.rack==='au'
        && root.querySelector('[data-register=K]').closest('.lamp-rack').dataset.rack==='uu'
        && word.querySelectorAll('.lamp-control-bit').length===2
        && lamps.length===50 && lamps[0].dataset.bit==='48' && lamps[47].dataset.bit==='1'
        && lamps[48].dataset.bit==='49' && lamps[49].dataset.bit==='50'
        && Math.max(...centers)-Math.min(...centers)<1
        && lamps[48].getBoundingClientRect().left > lamps[47].getBoundingClientRect().right
        && firstTitle.includes('BRZ[0]') && firstTitle.includes('48')
        && word.querySelector('.lamp-register-label')?.textContent==='BRZ[0]'
        && word.querySelector('.lamp-register-label').getBoundingClientRect().width>0
        && (() => {
          const control=word.querySelector('.lamp-control-bit');
          const regular=word.querySelector('.register-lamp:not(.lamp-control-bit)');
          const a=getComputedStyle(control), b=getComputedStyle(regular);
          return (a.backgroundColor!==b.backgroundColor || a.backgroundImage!==b.backgroundImage)
            && a.outlineStyle==='none';
        })()
        && root.querySelectorAll('.lamp-tier').length===16
        && root.querySelector('[data-reg="БРЧ[0]"]').dataset.tier==='2'
        && root.querySelector('[data-reg="БРЧ[0]"]').dataset.line==='upper'
        && root.querySelector('[data-reg="БРС[0]"]').dataset.line==='lower'
        && root.querySelector('[data-reg="БРЗ[0]"]').dataset.tier==='3'
        && root.querySelector('[data-reg=INTERRUPTS]').dataset.rack==='brus'
        && root.querySelector('[data-reg=INTERRUPTS]').dataset.tier==='4'
        && root.querySelector('[data-reg=M1]').dataset.tier==='2'
        && root.querySelector('[data-reg=A]').dataset.tier==='3'
        && root.querySelector('[data-reg="РП0"]').dataset.rack==='brus'
        && root.querySelector('[data-reg="РП0"]').dataset.tier==='1'
        && root.querySelector('[data-reg="РП7"]').dataset.tier==='1'
        && root.querySelector('[data-reg="M16"]').dataset.rack==='uu'
        && root.querySelector('[data-reg="M16"]').dataset.tier==='3'
        && root.querySelector('[data-reg="M23"]').dataset.rack==='uu'
        && root.querySelector('[data-reg="РИ"]').dataset.rack==='brus'
        && root.querySelector('[data-reg="РИ"]').dataset.tier==='4'
        && root.querySelector('[data-reg="РСП"]').dataset.rack==='uvu'
        && root.querySelector('[data-reg="РСП"]').dataset.tier==='1'
        && root.querySelectorAll('.lamp-column').length===3
        && root.querySelector('[data-rack="au"]').parentElement.dataset.column==='au-uvu'
        && root.querySelector('[data-rack="uvu"]').parentElement.dataset.column==='au-uvu'
        && !root.querySelector('[data-reg=A1], [data-reg=RM], [data-reg=RP0], [data-reg=M1_LOW]')
        && root.querySelector('[data-reg=RZ]').dataset.tier==='1'
        && !root.querySelector('[data-bank=read]').hidden;
    })()
    """)) throw new Exception("Register rows do not match the conditional rack/tier map or correction-bit order");
    foreach (int width in new[] { 1440, 1024, 768, 390, 320 })
    {
        await page.SetViewportSizeAsync(width, 900);
        if (!await page.EvaluateAsync<bool>("document.documentElement.scrollWidth<=innerWidth && document.getElementById('lampPanel').scrollWidth<=document.getElementById('lampPanel').clientWidth"))
            throw new Exception("Rack schematic overflows at " + width);
    }
    await page.SetViewportSizeAsync(1440, 1000);
    await page.SelectOptionAsync("#languageSelect", "ru");
    await page.Locator("#lampPanel").EvaluateAsync("e=>e.scrollTop=0");
    await page.ScreenshotAsync(new() { Path=Path.Combine(output,"lamp-panel-racks.png"), FullPage=true, Animations=ScreenshotAnimations.Disabled });
});
await Check("lamp-panel-config", async (page, _) =>
{
    // Rows are built before the tab is opened and before any machine snapshot.
    if (await page.Locator("#lampPanel .lamp-row").CountAsync() == 0)
        throw new Exception("Lamp rows were not pre-rendered");
    await page.ClickAsync("#panelTab");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel .lamp-rack') != null");
    if (!await page.EvaluateAsync<bool>("""
    (() => {
      const c = Besm6LampPanelConfig;
      return Object.isFrozen(c) && Object.isFrozen(c.registers.find(r => r.id === 'A').source.path)
        && c.placement === 'conditional-register-map'
        && c.racks.length === 4
        && c.registers.filter(r => r.bank === 'index').length === 15
        && c.registers.filter(r => r.bank === 'page').length === 8
        && c.registers.filter(r => r.bank === 'supervisor').length === 6
        && c.registers.filter(r => r.bank === 'commands').length === 4
        && c.registers.every(r => r.source && r.bits > 0)
        && document.querySelector('#lampPanel .lamp-map, #lampPanel .lamp-quad, #panelTezVisualize, [data-slot], [data-coordinate]') === null;
    })()
    """)) throw new Exception("Lamp panel configuration is invalid");
    if (await page.Locator("#lampPanel [data-register=M0]").GetAttributeAsync("data-known") != "false")
        throw new Exception("M0 was invented before the first sample");
    if (await page.Locator("#lampPanel [data-reg=BAZ], #lampPanel [data-reg=A1], #lampPanel [data-reg=RP0]").CountAsync() != 0
        || await page.Locator("#lampPanel [data-reg='РП0'], #lampPanel [data-reg=M16], #lampPanel [data-reg=РСП]").CountAsync() != 3
        || await page.Locator("#lampPanel .lamp-rack:visible").CountAsync() != 4
        || await page.Locator("#lampPanel .lamp-column:visible").CountAsync() != 3
        || await page.Locator("#lampPanel .lamp-row:visible").CountAsync() != await page.Locator("#lampPanel .lamp-row").CountAsync())
        throw new Exception("Unsupported registers were added or real register strips were not drawn up front");
    // Prove that the renderer reads new definitions, without adding a CPU observer.
    if (!await page.EvaluateAsync<bool>("""
    (() => {
      const root = document.getElementById('lampPanel').cloneNode(true);
      const config = { ...Besm6LampPanelConfig, buffers: [], registers: [{
        id: 'CONFIG-PROBE', bank: 'cpu', rack: 'uu', bits: 6,
        source: {snapshot: 'registers', path: ['r'], radix: 8}, availability: 'snapshot'
      }] };
      const panel = new Besm6LampPanel(root, config);
      panel.registers = { r: '77' }; panel.render();
      const row = root.querySelector('[data-register=CONFIG-PROBE]');
      return row.dataset.source === 'registers.r' && row.dataset.rack === 'uu'
        && row.dataset.reg === 'CONFIG-PROBE' && row.dataset.tier === '4'
        && row.querySelectorAll('.is-on').length === 6
        && [...row.querySelectorAll('[data-bit]')].map(l => l.dataset.bit).join(',') === '6,5,4,3,2,1';
    })()
    """)) throw new Exception("Register layout is not driven by the configuration");
    foreach (int width in new[] { 1440, 768, 390, 320 })
    {
        await page.SetViewportSizeAsync(width, 900);
        if (!await page.EvaluateAsync<bool>("document.documentElement.scrollWidth<=innerWidth && document.getElementById('lampPanel').scrollWidth<=document.getElementById('lampPanel').clientWidth"))
            throw new Exception("Lamp panel overflows at " + width);
    }
});
await Check("lamp-panel-registers", async (page, _) =>
{
    await page.ClickAsync("#panelTab");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-register=A]')?.dataset.known==='false'");
    if (await page.Locator("#lampPanel [data-register=A] .lamp-word .register-lamp").CountAsync() != 48)
        throw new Exception("A must expose all 48 main lamps before the first sample");
    if (await page.Locator("#lampPanel [data-register=A] .is-on").CountAsync() != 0)
        throw new Exception("Unknown register was presented as an active value");
    if (await page.Locator("#lampPanel [data-bank=control] .lamp-row").CountAsync() != 1
        || await page.Locator("#lampPanel [data-bank=control] .is-on").CountAsync() != 0)
        throw new Exception("Unavailable supervisor control lost its lamp strips");
    const ulong value = 0x800000000001;
    await Upload(page, Raw([Asm("xta 1002"), Asm("stop"), value]));
    await page.CheckAsync("input[value=debug]"); await page.ClickAsync("#run"); await Status(page, "Paused");
    await page.ClickAsync("#step");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-register=A]')?.dataset.value==='800000000001'");
    if (await page.Locator("#lampPanel [data-register=A] .is-on").CountAsync() != 2)
        throw new Exception("48-bit sample was truncated or had invented lit bits");
    foreach (int bit in new[] { 48, 1 })
        if (await page.Locator($"#lampPanel [data-register=A] [data-bit='{bit}']").GetAttributeAsync("data-on") != "true")
            throw new Exception("Incorrect bit order: " + bit);
    if (await page.Locator("#lampPanel [data-register=M1] .register-lamp").CountAsync() != 15)
        throw new Exception("Index registers must have 15 lamps, not 48");
    if (await page.Locator("#lampPanel [data-register=A] .lamp-correction .register-lamp").CountAsync() != 0)
        throw new Exception("A must not invent correction bits missing from its snapshot");
    if (await page.Locator("#lampPanel .lamp-row .lamp-register-label").CountAsync() == 0
        || !await page.Locator("#lampPanel [data-register=A] .lamp-register-label").IsVisibleAsync())
        throw new Exception("Register labels are not shown to the left of the lamps");
    foreach (int radix in new[] { 16, 10, 8 })
    {
        await page.SelectOptionAsync("#numberBase", radix.ToString());
        string expected = Convert.ToString((long)value, radix).ToUpperInvariant();
        if (radix != 10) expected = expected.PadLeft(radix == 8 ? 16 : 12, '0');
        await page.WaitForFunctionAsync("text=>document.querySelector('#lampPanel [data-register=A]').title.includes(text)", expected);
        if (await page.Locator("#lampPanel [data-register=A] .is-on").CountAsync() != 2) throw new Exception("Changing radix changed bits");
    }
    await page.SelectOptionAsync("#languageSelect", "ru");
    if (await page.Locator("#panelTab").InnerTextAsync() != "Пульт") throw new Exception("Panel label was not translated");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-bank=cpu] h6').textContent==='Основные регистры'");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-register=\"БРЗ[0]\"] .lamp-register-label')?.textContent==='БРЗ[0]'");
    if (await page.Locator("#lampPanel [data-rack=brus] > .lamp-rack-heading").InnerTextAsync() != "БРУС")
        throw new Exception("Rack heading was not translated to Russian");
    if (await page.Locator("#lampPanel [data-register=K] .lamp-register-label").InnerTextAsync() != "СчАК (K)")
        throw new Exception("The counter label was not translated to Russian");
    await page.SelectOptionAsync("#languageSelect", "en");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-register=\"БРЗ[0]\"] .lamp-register-label')?.textContent==='BRZ[0]'");
    if (await page.Locator("#lampPanel [data-rack=brus] > .lamp-rack-heading").InnerTextAsync() != "BRUS")
        throw new Exception("Rack heading was not translated to English");
    if (await page.Locator("#lampPanel [data-register=K] .lamp-register-label").InnerTextAsync() != "SchAK (K)")
        throw new Exception("The counter label was not translated to English");
    await page.ClickAsync("#reset"); await Status(page, "Idle");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-register=A]').dataset.value==='0'");
    if (await page.Locator("#lampPanel [data-register=A] .is-on").CountAsync() != 0) throw new Exception("Reset kept old lit bits");
});
await Check("lamp-panel-live", async (page, _) =>
{
    await Upload(page, loop); await page.FillAsync("#instructionLimit", "0");
    await page.ClickAsync("#panelTab"); await page.ClickAsync("#run"); await Status(page, "Running");
    await page.CheckAsync("#panelLive");
    if (!await page.Locator("#autoRefresh").IsCheckedAsync()) throw new Exception("Panel created an independent refresh setting");
    await page.WaitForFunctionAsync("window.__events.filter(e=>e.type==='registers' && e.data.instructions>0).length>=3");
    await page.WaitForFunctionAsync("document.getElementById('lampPanel').dataset.state==='Running'");
    await page.ClickAsync("#pause"); await Status(page, "Paused");
    await page.WaitForFunctionAsync("document.getElementById('lampPanel').dataset.state==='Paused'");
    await page.UncheckAsync("#autoRefresh");
    if (await page.Locator("#panelLive").IsCheckedAsync()) throw new Exception("Auto-refresh toggle did not synchronize");
    await page.ClickAsync("#panelRefresh");
    await page.ClickAsync("#stop"); await Status(page, "Halted");
    await page.WaitForFunctionAsync("document.getElementById('lampPanel').dataset.state==='Halted'");
});
await Check("lamp-panel-buffers", async (page, _) =>
{
    const ulong value = 0x800000000001;
    await Upload(page, Raw([Asm("xta 1003, atx 1004"), Asm("stop"), 0UL, value, 0UL]));
    await SelectProfile(page, "supervisor-functional");
    await page.CheckAsync("input[value=debug]"); await page.ClickAsync("#run"); await Status(page, "Paused");
    await page.ClickAsync("#panelTab");
    await page.ClickAsync("#step");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-register=A]')?.dataset.value==='800000000001'");
    await page.ClickAsync("#step");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-bank=write] .lamp-row[data-value=\"800000000001\"]')");
    if (await page.Locator("#lampPanel [data-bank=write] .lamp-row[data-width='48']").CountAsync() != 8) throw new Exception("Mapped physical BRZ slots were not preserved");
    if (await page.Locator("#lampPanel [data-bank=instruction] .lamp-row[data-width='48']").CountAsync() != 4) throw new Exception("Mapped physical BRS slots were not preserved");
    var word = page.Locator("#lampPanel [data-register='БРЗ[0]']");
    if (await word.Locator(".register-lamp").CountAsync() != 50 || await word.Locator(".lamp-word .register-lamp").CountAsync() != 48
        || await word.Locator(".lamp-correction .register-lamp").CountAsync() != 2)
        throw new Exception("BRZ must expose a 48-bit word followed by correction bits 49/50");
    var addressRow = page.Locator("#lampPanel [data-bank=instruction] .lamp-row[data-width='15']").First;
    if (await addressRow.CountAsync() == 0 || await addressRow.Locator(".register-lamp").CountAsync() != 15)
        throw new Exception("15-bit address rows must expose 15 lamps, not 8");
    if (await page.Locator("#lampPanel [data-bank=instruction] .lamp-row:not([hidden])").CountAsync() == 0) throw new Exception("BRS snapshot was not displayed");
    if (await page.Locator("#lampPanel [data-bank=instruction] .lamp-row[data-width='48'][data-known='true']").CountAsync() == 0
        || await page.Locator("#lampPanel [data-bank=instruction] .lamp-row[data-width='48'] .is-on").CountAsync() == 0)
        throw new Exception("Functional supervisor did not expose BRS contents");
    if (await page.Locator("#lampPanel [data-bank=read] .lamp-row[data-width='48']").CountAsync() != 4) throw new Exception("Functional supervisor omitted the BRCh lamp strips");
    if (await page.Locator("#lampPanel [data-bank=read] .lamp-row[data-width='48'][data-known='false']").CountAsync() != 4
        || await page.Locator("#lampPanel [data-bank=read] .is-on").CountAsync() != 0)
        throw new Exception("Unavailable BRCh lamps were presented as sampled bits");
    if (await page.Locator("#lampPanel [data-bank=commands] .lamp-row").CountAsync() != 4
        || await page.Locator("#lampPanel [data-bank=commands] .lamp-row[data-known='false']").CountAsync() != 4)
        throw new Exception("Functional supervisor invented BAK contents");
    if (!await page.Locator("#lampPanel [data-bank=read]").IsVisibleAsync())
        throw new Exception("BRCh lamps must stay in place, unlit outside hardware execution");
    foreach (int width in new[] { 1440, 768, 390, 320 })
    {
        await page.SetViewportSizeAsync(width, 900);
        if (!await page.EvaluateAsync<bool>("document.documentElement.scrollWidth<=innerWidth && document.getElementById('lampPanel').scrollWidth<=document.getElementById('lampPanel').clientWidth"))
            throw new Exception("Lamp panel overflows at " + width);
    }
    await page.SetViewportSizeAsync(1440, 900);
    await page.Locator("#lampPanel [data-bank=write]").ScrollIntoViewIfNeededAsync();
    await page.ScreenshotAsync(new() { Path=Path.Combine(output,"lamp-panel.png"), FullPage=true, Animations=ScreenshotAnimations.Disabled });
});
await Check("lamp-panel-supervisor-registers", async (page, _) =>
{
    var config = JsonSerializer.Deserialize<Besm6.Runtime.Loading.MachineJobConfiguration>(
        File.ReadAllText("examples/machines/supervisor-functional.json"),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    static ulong Word(string text) => Besm6.Architecture.Memory.MemoryWord50.Form(new(Asm(text)), false, false).RawValue;
    config.MemoryWords = new()
    {
        new() { Address = 8, Raw50 = Word("xta 20, mod 20") },
        new() { Address = 9, Raw50 = Word("xta 21, mod 30") },
        new() { Address = 10, Raw50 = Word("xta 22, mod 36") },
        new() { Address = 11, Raw50 = Word("xta 23, ext 31") },
        new() { Address = 12, Raw50 = Word("xta 24, ext 34") },
        new() { Address = 13, Raw50 = Word("stop, stop") },
        new() { Address = 16, Raw50 = Besm6.Architecture.Memory.MemoryWord50.Form(new(0x20C41), true, true).RawValue },
        new() { Address = 17, Raw50 = Besm6.Architecture.Memory.MemoryWord50.Form(new(0xA5UL << 20), true, true).RawValue },
        new() { Address = 18, Raw50 = Besm6.Architecture.Memory.MemoryWord50.Form(new(0x800), true, true).RawValue },
        new() { Address = 19, Raw50 = Besm6.Architecture.Memory.MemoryWord50.Form(new(1), true, true).RawValue },
        new() { Address = 20, Raw50 = Besm6.Architecture.Memory.MemoryWord50.Form(new(0x200), true, true).RawValue }
    };
    config.InstructionLimit = 20;
    await Upload(page, JsonSerializer.Serialize(config, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), "supervisor-registers.json");
    await page.ClickAsync("#panelTab"); await page.ClickAsync("#run"); await Status(page, "Completed");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-reg=\"РП0\"]')?.dataset.known==='true'");
    if (await page.Locator("#lampPanel [data-reg='РП0'] .is-on").CountAsync() != 5)
        throw new Exception("RP0 did not show four assignment pages");
    if (await page.Locator("#lampPanel [data-reg='РЗ0'] .is-on").CountAsync() != 4
        || await page.Locator("#lampPanel [data-reg='RZ'] .is-on").CountAsync() != 4)
        throw new Exception("RZ did not show the written protection mask");
    if (await page.Locator("#lampPanel [data-reg='РИ'] .is-on").CountAsync() != 1)
        throw new Exception("RI did not show the written interrupt mask");
    if (await page.Locator("#lampPanel [data-reg='INTERRUPTS'] .is-on").CountAsync() != 1)
        throw new Exception("RGP did not show the raised external interrupt");
    if (await page.Locator("#lampPanel [data-reg='МСП'] .is-on").CountAsync() != 1)
        throw new Exception("MSP did not show the written peripheral mask");
    if (await page.Locator("#lampPanel [data-reg='CONTROL'] .is-on").CountAsync() != 3)
        throw new Exception("M17 did not show the supervisor control flags");
});
await Check("lamp-panel-hardware", async (page, _) =>
{
    var config = System.Text.Json.JsonSerializer.Deserialize<Besm6.Runtime.Loading.MachineJobConfiguration>(
        File.ReadAllText("examples/machines/supervisor-hardware.json"), new JsonSerializerOptions { PropertyNameCaseInsensitive=true })!;
    config.MemoryWords = new() {
        new() { Address=8, Raw50=Besm6.Architecture.Memory.MemoryWord50.Form(new(Asm("xta 20, aax 20")),false,false).RawValue },
        new() { Address=9, Raw50=Besm6.Architecture.Memory.MemoryWord50.Form(new(Asm("stop, stop")),false,false).RawValue },
        new() { Address=16, Raw50=Besm6.Architecture.Memory.MemoryWord50.Form(new(12345),true,true).RawValue }
    };
    config.Timing!.ControlDurationsNs["Xta"] = 300; config.Timing.ControlDurationsNs["Aax"] = 300;
    await Upload(page,JsonSerializer.Serialize(config, new JsonSerializerOptions { PropertyNamingPolicy=JsonNamingPolicy.CamelCase }),"lamp-native.json");
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-hardware") throw new Exception("Native hardware image did not select the hardware model");
    await page.ClickAsync("#panelTab"); await page.ClickAsync("#run"); await Status(page,"Completed");
    await page.WaitForFunctionAsync("document.querySelectorAll('#lampPanel [data-bank=read] .lamp-row[data-width=\"48\"]').length===4");
    await page.WaitForFunctionAsync("document.querySelector('#lampPanel [data-bank=read] .lamp-row[data-value=\"3039\"]')");
    if (await page.Locator("#lampPanel [data-bank=commands] .lamp-row").CountAsync() != 4)
        throw new Exception("Hardware BAK lamp strips were not created");
    var meta = await page.Locator("#lampPanel [data-bank=read] .lamp-row[data-value='3039']").GetAttributeAsync("title") ?? "";
    if (!meta.Contains("Ready=0") || !meta.Contains("Active=0")) throw new Exception("Consumed BRCh was shown as ready/active");
});
await Check("supervisor-hardware-dub", async (page, _) =>
{
    await Upload(page, tiny);
    await SelectProfile(page, "supervisor-hardware");
    await page.CheckAsync("input[value=full]");
    await page.ClickAsync("#run"); await Status(page, "Completed");
    if (!string.IsNullOrWhiteSpace(await page.Locator("#error").InnerTextAsync()))
        throw new Exception("Supervisor hardware rejected a .dub job");
    var detail = await page.EvaluateAsync<JsonElement>("window.__events.findLast(e=>e.type==='machineRegisters').data");
    if (detail.GetProperty("executionModel").GetString() != "Hardware")
        throw new Exception(".dub in supervisor hardware did not use the hardware model");
    if (!detail.GetProperty("buffers").EnumerateArray().Any(buffer => buffer.GetProperty("name").GetString() == "БРЧ"))
        throw new Exception("Hardware .dub run did not expose BRCh");
});
await Check("supervisor-hardware-dub-extracode", async (page, _) =>
{
    // Octal 070 is extracode 56. Its supervisor vector 0170 (decimal 376) is the
    // next word, which holds a left-half STOP, so the job must halt immediately.
    ulong extracode = (ulong)0x38 << 36; // *70 0 in the left half
    ulong stop = (ulong)0xD8 << 36;      // STOP 0 in the left half
    await Upload(page, Raw([extracode, stop], 375), "extracode.dub");
    await SelectProfile(page, "supervisor-hardware");
    await page.CheckAsync("input[value=full]");
    await page.ClickAsync("#run"); await Status(page, "Completed");
    if (!string.IsNullOrWhiteSpace(await page.Locator("#error").InnerTextAsync()))
        throw new Exception("Supervisor hardware rejected a .dub extracode job");
    var completed = await page.EvaluateAsync<JsonElement>("window.__events.findLast(e=>e.type==='completed').data");
    if (!completed.GetProperty("stopped").GetBoolean()) throw new Exception("Extracode job did not halt by STOP");
    if (completed.GetProperty("instructions").GetInt64() != 2)
        throw new Exception("Extracode and STOP were not the only retired instructions");
    var detail = await page.EvaluateAsync<JsonElement>("window.__events.findLast(e=>e.type==='machineRegisters').data");
    if (detail.GetProperty("executionModel").GetString() != "Hardware")
        throw new Exception(".dub extracode run did not use the hardware model");
    if (detail.GetProperty("hardwareNanoseconds").GetUInt64() != 3340)
        throw new Exception("Two 900 ns fetches + 7*110 ns extracode entry + 7*110 ns STOP equal 3340 ns");
});
await Check("supervisor-hardware-dub-debug", async (page, _) =>
{
    await Upload(page, tiny);
    await SelectProfile(page, "supervisor-hardware");
    await page.CheckAsync("input[value=debug]");
    await page.ClickAsync("#run"); await Status(page, "Paused");
    await page.ClickAsync("#step"); await Status(page, "Paused");
    await page.ClickAsync("#resume"); await Status(page, "Completed");
    if (!string.IsNullOrWhiteSpace(await page.Locator("#error").InnerTextAsync()))
        throw new Exception("Supervisor hardware .dub debug run failed");
});
await Check("panel-visualization", async (page, context) =>
{
    const ulong value = 0x800000000001;
    await Upload(page, Raw([Asm("xta 1002"), Asm("stop"), value]));
    await page.CheckAsync("input[value=debug]"); await page.ClickAsync("#run"); await Status(page, "Paused");
    string id = await page.EvaluateAsync<string>("window.__sessionId");
    await page.ClickAsync("#panelTab");
    string href = await page.Locator("#panelVisualize").GetAttributeAsync("href") ?? "";
    if (!href.Contains("panel.html?session=" + id)) throw new Exception("Visualization link does not target this session");

    var viz = await context.NewPageAsync();
    viz.SetDefaultTimeout(20000);
    viz.PageError += (_, message) => Console.WriteLine("VIZ PAGE ERROR " + message);
    await viz.SetViewportSizeAsync(1600, 900);
    await viz.GotoAsync(root + "/panel.html?session=" + Uri.EscapeDataString(id));
    await viz.WaitForFunctionAsync("document.querySelectorAll('#lampPanel .lamp-rack').length===4");
    await viz.WaitForFunctionAsync("document.getElementById('vizSession').textContent.startsWith('Live mirror')");
    await page.ClickAsync("#step");
    await viz.WaitForFunctionAsync("document.querySelector('#lampPanel [data-register=A]')?.dataset.value==='800000000001'");
    await viz.WaitForFunctionAsync("document.getElementById('lampPanel').dataset.state==='Paused'");
    if (await viz.Locator("#lampPanel .lamp-map").CountAsync() != 0) throw new Exception("Visualization still contains the old register map");
    double[] tops = await viz.Locator("#lampPanel .lamp-column").EvaluateAllAsync<double[]>("columns => columns.map(c => c.getBoundingClientRect().top)");
    if (tops.Distinct().Count() != 1) throw new Exception("Visualization columns are not in one row");
    if (!await viz.Locator("#lampPanel [data-register=A] .lamp-register-label").IsVisibleAsync())
        throw new Exception("Visualization lost register labels");
    await viz.SelectOptionAsync("#languageSelect", "ru");
    await viz.WaitForFunctionAsync("document.querySelector('#lampPanel [data-register=\"БРЗ[0]\"] .lamp-register-label')?.textContent==='БРЗ[0]'");
    if (await viz.Locator("#lampPanel [data-rack=brus] > .lamp-rack-heading").InnerTextAsync() != "БРУС")
        throw new Exception("Visualization did not translate register labels and rack headings");
    await viz.ScreenshotAsync(new() { Path=Path.Combine(output,"panel-visualization.png"), FullPage=true, Animations=ScreenshotAnimations.Disabled });
    await viz.CloseAsync();
});
await Check("lamp-panel-samples", async (page, _) =>
{
    await page.ClickAsync("#panelTab");
    if (!await page.EvaluateAsync<bool>("""
    (() => {
      const host = document.createElement('div'); host.innerHTML = '<div class="lamp-banks"></div>';
      const panel = new Besm6LampPanel(host);
      panel.registers = { a: '800000000001', y: '0', k: '1', r: '0', c: '0', m: Array(16).fill('1') };
      panel.detail = { pageAssignment: [3], operandProtection: 1, registers: [
        { name: 'M16', value: 9, width: 15, access: 'ReadWrite', address: '20B' },
        { name: 'M17', value: 0x403, width: 15, access: 'WriteOnly', address: '21B' },
        { name: 'M23', value: 0x13, width: 15, access: 'ReadWrite', address: '27B' },
        { name: 'M26', value: 0x100, width: 15, access: 'ReadWrite', address: '32B' },
        { name: 'M27', value: 0x101, width: 15, access: 'ReadWrite', address: '33B' },
        { name: 'M28', value: 0x8102, width: 16, access: 'WriteOnly', address: '34B' },
        { name: 'M29', value: 0x8103, width: 16, access: 'WriteOnly', address: '35B' },
        { name: 'RZ0', value: 0xA5, width: 8, access: 'WriteOnly', address: '030' },
        { name: 'RP0', value: 1, width: 9, access: 'WriteOnly', address: '020' },
        { name: 'RP1', value: 2, width: 9, access: 'WriteOnly', address: '020' },
        { name: 'RP2', value: 3, width: 9, access: 'WriteOnly', address: '020' },
        { name: 'RP3', value: 4, width: 9, access: 'WriteOnly', address: '020' },
        { name: 'РГПр', value: 0x800000000001, width: 48, access: 'ReadOnly', address: '0237' },
        { name: 'РСП', value: 0x200, width: 24, access: 'ReadOnly' },
        { name: 'РИ', value: 0x800, width: 48, access: 'WriteOnly', address: '0036' },
        { name: 'МСП', value: 0x200, width: 24, access: 'WriteOnly' }
      ], buffers: [
        { name: 'БРЧ', slot: 0, value: 2, raw50: (1n << 48n | 2n).toString() },
        { name: 'БРС', slot: 0, value: 1, raw50: (1n << 49n | 1n).toString() },
        { name: 'БРЗ', slot: 0, value: 1, raw50: '1' },
        { name: 'БРЗ', slot: 1, value: 2, raw50: '2' }
      ] };
      panel.render();
      const row = id => host.querySelector(`[data-reg="${id}"]`);
      const on = (id, bit) => row(id).querySelector(`[data-bit="${bit}"]`).dataset.on === 'true';
      const correct = on('БРЧ[0]', 2) && on('БРЧ[0]', 49) && !on('БРЧ[0]', 50)
        && on('БРС[0]', 1) && on('БРС[0]', 50) && !on('БРС[0]', 49)
        && on('БРЗ[0]', 1) && on('БРЗ[1]', 2) && !on('БРЗ[0]', 2)
        && on('RZ', 1) && !row('RP0')
        && on('CONTROL', 1) && on('CONTROL', 2) && on('CONTROL', 11)
        && on('M28', 2) && on('M28', 16)
        && on('РЗ0', 1) && on('РЗ0', 8)
        && on('РП0', 1) && on('РП0', 11) && on('РП0', 19) && on('РП0', 20) && on('РП0', 30)
        && on('INTERRUPTS', 1) && on('INTERRUPTS', 48) && on('РСП', 10)
        && row('РП0').dataset.source === 'detail.registers.RP0,RP1,RP2,RP3'
        && on('M1', 1) && !row('M1_LOW')
        && row('A').querySelectorAll('.lamp-control-bit').length === 0
        && !row('RM');
      const observer = new MutationObserver(() => {});
      observer.observe(host, { subtree: true, childList: true, attributes: true, characterData: true });
      panel.render();
      const unchanged = observer.takeRecords().length === 0; observer.disconnect();
      panel.detail = { buffers: [
        { name: 'БРС (MRU)', slot: 0, value: 3, raw50: '3', address: 7 },
        { name: 'БРС', slot: 0, value: 4, raw50: '4' }
      ] }; panel.render();
      const physicalPreferred = on('БРС[0]', 3) && !on('БРС[0]', 1)
        && row('БРС[0]:address').dataset.known === 'false';
      panel.detail = { buffers: [{ name: 'БРС (MRU)', slot: 0, value: 3, raw50: '3', address: 7 }] };
      panel.render();
      const mru = row('БРС[0]').title.includes(Besm6I18n.t('MRU order, not physical slots'))
        && row('БРС[0]:address').dataset.value === '7';
      panel.registers = { a: '1000000000000', r: -1 }; panel.detail = null; panel.render();
      return correct && unchanged && physicalPreferred && mru
        && !row('A').hidden && !row('R').hidden && !row('БРС[0]').hidden
        && row('A').dataset.known === 'false' && row('R').dataset.known === 'false'
        && row('БРС[0]').querySelectorAll('.is-on').length === 0;
    })()
    """)) throw new Exception("Register samples, correction bits, missing data or snapshot reuse are incorrect");
});
await Check("lamp-panel-throttle", async (page, _) =>
{
    if (!await page.EvaluateAsync<bool>("""
    async () => {
      const host = document.createElement('div'); host.innerHTML = '<div class="lamp-banks"></div>';
      const panel = new Besm6LampPanel(host);
      const row = () => host.querySelector('[data-reg=A]');
      panel.state = 'Running'; panel.lastPaint = -Infinity;
      panel.registers = { a: '1' }; panel.render();
      const first = panel.lastPaint;
      panel.registers = { a: '2' }; panel.render();
      panel.updateRegisters({ a: '4' });
      if (row().dataset.value !== '1') return false;
      await new Promise(resolve => setTimeout(resolve, 1150));
      if (row().dataset.value !== '4' || panel.lastPaint - first < 1000) return false;
      panel.updateRegisters({ a: '8' });
      panel.updateState('Paused');
      await new Promise(requestAnimationFrame);
      return row().dataset.value === '8' && panel.repaintTimer === 0;
    }
    """)) throw new Exception("RUN repaints faster than once per second, loses the latest value or delays pause");
});
await Check("panel-visualization-live", async (page, context) =>
{
    string job = Raw([Asm("utm 1(1), ita 1"), Asm("atx 1004, uj 1000"), 0UL, 0UL, 0UL]);
    await Upload(page, job); await page.FillAsync("#instructionLimit", "1000000000");
    await page.CheckAsync("input[value=full]");
    await page.ClickAsync("#run"); await Status(page, "Running");
    if (await page.Locator("#autoRefresh").IsCheckedAsync()) throw new Exception("Live mirror test requires console Auto-refresh off");
    string id = await page.EvaluateAsync<string>("window.__sessionId");
    var viz = await context.NewPageAsync();
    viz.SetDefaultTimeout(20000);
    await viz.SetViewportSizeAsync(1600, 900);
    await viz.GotoAsync(root + "/panel.html?session=" + Uri.EscapeDataString(id));
    await viz.WaitForFunctionAsync("document.querySelector('#lampPanel [data-register=A]')?.dataset.known==='true'");
    string before = await viz.Locator("#lampPanel [data-register=A]").GetAttributeAsync("data-value") ?? "";
    await viz.WaitForFunctionAsync("value => document.querySelector('#lampPanel [data-register=A]').dataset.value !== value", before);
    await page.WaitForFunctionAsync("window.__events.filter(e=>e.type==='registers' && e.data.instructions>0).length>=3");
    if (!await page.EvaluateAsync<bool>("""
      (() => {
        const samples = window.__events.filter(e => e.type === 'registers' && e.data.instructions > 0);
        return samples.slice(1).every((sample, i) => sample.at - samples[i].at >= 950);
      })()
      """)) throw new Exception("Console and mirror exceed their shared one-second RUN snapshot budget");
    await page.ClickAsync("#stop"); await Status(page, "Halted");
    await viz.CloseAsync();
});
await Check("debug-auto-step", async (page, _) =>
{
    await Upload(page, loop); await page.FillAsync("#instructionLimit", "0");
    await page.CheckAsync("input[value=debug]"); await page.ClickAsync("#run"); await Status(page, "Paused");
    if (await page.Locator("#stepDelay").InputValueAsync() != "1") throw new Exception("Default step delay must be one second");
    await page.FillAsync("#stepDelay", "0.01");
    if (!await page.EvaluateAsync<bool>("document.getElementById('stepDelay').checkValidity()"))
        throw new Exception("The minimum step delay must accept 0.01 seconds");
    await page.FillAsync("#stepDelay", "1");
    await page.EvaluateAsync("window.__autoStarted=performance.now();window.__autoEventOffset=window.__events.length");
    await page.CheckAsync("#autoStep");
    if (await page.Locator("#step").IsEnabledAsync() || !await page.Locator("#pause").IsEnabledAsync())
        throw new Exception("Auto-step controls allow overlapping manual steps or cannot be paused");
    await page.WaitForFunctionAsync("Number(document.getElementById('instructionCount').textContent.split(' ')[0])>=2");
    var intervals = await page.EvaluateAsync<double[]>("""
    (()=>{
      const events=window.__events.slice(window.__autoEventOffset).filter(e=>e.type==='registers'&&e.data.instructions>0);
      const first=events.find(e=>e.data.instructions===1), second=events.find(e=>e.data.instructions===2);
      return [first.at-window.__autoStarted,second.at-first.at];
    })()
    """);
    if (intervals.Any(delay => delay < 850)) throw new Exception("Automatic steps ignored the one-second delay");
    await page.ClickAsync("#pause"); await Status(page, "Paused");
    if (await page.Locator("#autoStep").IsCheckedAsync()) throw new Exception("Pause did not disable automatic steps");
    string paused = await page.Locator("#instructionCount").InnerTextAsync();
    await Task.Delay(1200);
    if (await page.Locator("#instructionCount").InnerTextAsync() != paused) throw new Exception("Automatic steps continued after Pause");
    await page.FillAsync("#stepDelay", "0.1"); await page.CheckAsync("#autoStep");
    await page.WaitForFunctionAsync("Number(document.getElementById('instructionCount').textContent.split(' ')[0])>=5");
    // Changing the delay while enabled cancels the old timer and uses the new value.
    await page.FillAsync("#stepDelay", "0"); await page.Locator("#stepDelay").DispatchEventAsync("change");
    if (await page.Locator("#autoStep").IsCheckedAsync()) throw new Exception("Invalid delay did not stop auto-step");
    await page.FillAsync("#stepDelay", "0.2"); await page.CheckAsync("#autoStep");
    await page.ClickAsync("#reset"); await Status(page, "Idle");
    if (await page.Locator("#autoStep").IsCheckedAsync() || await page.Locator("#autoStep").IsEnabledAsync())
        throw new Exception("Reset left automatic stepping armed");
});
await Check("debug-auto-step-completion", async (page, _) =>
{
    await Upload(page); await page.CheckAsync("input[value=debug]");
    await page.ClickAsync("#run"); await Status(page, "Paused");
    await page.FillAsync("#stepDelay", "0.1"); await page.CheckAsync("#autoStep");
    await Status(page, "Completed");
    if (await page.Locator("#autoStep").IsCheckedAsync() || await page.Locator("#autoStep").IsEnabledAsync())
        throw new Exception("Completion did not stop automatic stepping");
    await page.CheckAsync("input[value=full]"); await page.ClickAsync("#run"); await Status(page, "Completed");
    if (await page.Locator("#autoStep").IsEnabledAsync()) throw new Exception("Full run exposes debug auto-step");
});
await Check("debug", async (page, _) =>
{
    await Upload(page);
    await page.CheckAsync("input[value=debug]");
    await page.ClickAsync("#run"); await Status(page, "Paused");
    await page.ClickAsync("#step");
    await page.WaitForFunctionAsync("/^1 instructions?$/.test(document.getElementById('instructionCount').textContent)");
    await page.ClickAsync("#resume"); await Status(page, "Completed");
    if (!string.IsNullOrEmpty(await page.Locator("#error").InnerTextAsync())) throw new Exception("Unexpected error");
});
await Check("full", async (page, _) =>
{
    await Upload(page, File.ReadAllText("tests/Besm6.Integration.Tests/raw/hello.dub"));
    await page.CheckAsync("input[value=full]");
    await page.ClickAsync("#run"); await Status(page, "Completed");
    if (!(await page.Locator("#printOutput").InnerTextAsync()).Contains("HI")) throw new Exception("Expected guest output HI");
});
foreach (var (path, expected) in new[] { ("examples/fortran.dub", "HELLO, WORLD!"), ("examples/forex.dub", "HELLO, WORLD!"), ("examples/b/hello.dub", "HELLO, B!") })
    await Check("source-" + Path.GetFileNameWithoutExtension(path), async (page, _) =>
    {
        await Upload(page, File.ReadAllText(path), Path.GetFileName(path));
        await page.CheckAsync("input[value=full]");
        await page.ClickAsync("#run"); await Status(page, "Completed");
        string text = await GuestOutput(page);
        await File.WriteAllTextAsync(Path.Combine(output, Path.GetFileName(path) + ".out.txt"), text);
        if (!text.Split('\n').Any(line => line.Trim().Equals(expected, StringComparison.OrdinalIgnoreCase)))
            throw new Exception("Expected printed line: " + expected);
    });
await Check("default-full", async (page, _) =>
{
    if (!await page.Locator("input[value=full]").IsCheckedAsync()) throw new Exception("Full run must be selected by default");
    await Upload(page); await page.ClickAsync("#run"); await Status(page, "Completed");
});
await Check("original-label", async (page, _) =>
{
    await page.SelectOptionAsync("#languageSelect", "ru");
    if (await page.Locator("#speed option[value=original]").TextContentAsync() != "Оригинальная")
        throw new Exception("Original must be translated as Оригинальная");
});
await Check("pause-step-stop", async (page, _) =>
{
    await page.CheckAsync("input[value=debug]");
    await Upload(page, loop); await page.ClickAsync("#run"); await Status(page, "Paused");
    await page.ClickAsync("#resume"); await Status(page, "Running");
    await page.ClickAsync("#pause"); await Status(page, "Paused");
    await page.ClickAsync("#step"); await page.ClickAsync("#stop"); await Status(page, "Halted");
    await page.ClickAsync("#run"); await Status(page, "Paused");
});
await Check("invalid-job", async (page, _) =>
{
    await page.CheckAsync("input[value=debug]");
    await Upload(page, "`9999\n"); await page.ClickAsync("#run"); await Status(page, "Failed");
    if (string.IsNullOrWhiteSpace(await page.Locator("#error").InnerTextAsync())) throw new Exception("Missing error");
    await Upload(page); await page.ClickAsync("#run"); await Status(page, "Paused");
});
await Check("instruction-limit", async (page, _) =>
{
    await Upload(page, loop); await page.CheckAsync("input[value=full]");
    await page.FillAsync("#instructionLimit", "10"); await page.ClickAsync("#run"); await Status(page, "Failed");
    if (string.IsNullOrWhiteSpace(await page.Locator("#error").InnerTextAsync())) throw new Exception("Limit reached without explanation");
});
await Check("instruction-limit-zero", async (page, _) =>
{
    await Upload(page, loop); await page.CheckAsync("input[value=full]");
    await page.FillAsync("#instructionLimit", "0"); await page.ClickAsync("#run"); await Status(page, "Running");
    await page.ClickAsync("#stop"); await Status(page, "Halted");
});
await Check("invalid-options", async (page, _) =>
{
    await page.CheckAsync("input[value=debug]");
    await Upload(page); await page.FillAsync("#instructionLimit", "1000000001"); await page.ClickAsync("#run");
    await page.WaitForFunctionAsync("document.getElementById('error').textContent.length > 0");
    await page.FillAsync("#instructionLimit", "20"); await page.ClickAsync("#run"); await Status(page, "Paused");
});
await Check("reconnect", async (page, context) =>
{
    await page.CheckAsync("input[value=debug]");
    await Upload(page);
    await page.EvaluateAsync("window.__sockets[0].close(1000, 'Browser reconnect check')");
    await page.WaitForFunctionAsync("window.__sockets.length > 1 && document.getElementById('connection').textContent === 'Connected' && !document.getElementById('file').disabled", null, new() { Timeout = 15000 });
    await Upload(page); await page.ClickAsync("#run"); await Status(page, "Paused");
});
await Check("multiple-sessions", async (first, _) =>
{
    await using var secondContext = await browser.NewContextAsync(new() { Locale = "en-US" });
    await using var thirdContext = await browser.NewContextAsync(new() { Locale = "en-US" });
    var others = await Task.WhenAll(Open(secondContext), Open(thirdContext));
    var second = others[0]; var third = others[1];
    await first.CheckAsync("input[value=debug]");
    await second.CheckAsync("input[value=debug]");
    string Marker(int value) => "*trans-main:1000\n`0010100200000000\n`0330000000000000\n`000000000000000" + value + "\n*end file\n";
    await Task.WhenAll(Upload(first, Marker(1), "first.dub"), Upload(second, Marker(2), "second.dub"),
        Upload(third, File.ReadAllText("tests/Besm6.Integration.Tests/raw/hello.dub"), "third.dub"));
    var ids = await Task.WhenAll(new[] { first, second, third }.Select(p => p.EvaluateAsync<string>("window.__sessionId")));
    if (ids.Distinct().Count() != 3) throw new Exception("Sessions share an ID");
    foreach (string id in ids) if (!Directory.Exists(Path.Combine(RepositoryPaths.WebSessionsDirectory, id))) throw new Exception("Session directory missing");
    await third.CheckAsync("input[value=full]");
    await Task.WhenAll(first.ClickAsync("#run"), second.ClickAsync("#run"), third.ClickAsync("#run"));
    await Task.WhenAll(Status(first, "Paused"), Status(second, "Paused"), Status(third, "Completed"));
    await Task.WhenAll(first.ClickAsync("#step"), second.ClickAsync("#step"));
    string valueScript = "value => [...document.querySelectorAll('#registers .register')].find(e=>e.querySelector('dt').textContent==='A').querySelector('dd').textContent === value";
    await Task.WhenAll(first.WaitForFunctionAsync(valueScript, "0000000000000001"), second.WaitForFunctionAsync(valueScript, "0000000000000002"));
    await second.FillAsync("#address", "1002"); await second.PressAsync("#address", "Enter");
    await second.WaitForFunctionAsync("document.getElementById('memory').textContent.startsWith('01002  0000000000000002')");
    if ((await third.Locator("#printOutput").InnerTextAsync()).Trim() != "HI") throw new Exception("Output mixed between sessions");
    await first.CloseAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    while (Directory.Exists(Path.Combine(RepositoryPaths.WebSessionsDirectory, ids[0]))) await Task.Delay(100, timeout.Token);
    await second.ClickAsync("#resume"); await Status(second, "Completed");
    if (!(await third.Locator("#printOutput").InnerTextAsync()).Contains("HI")) throw new Exception("Other session lost output");
    Console.WriteLine("SESSION IDS " + string.Join(", ", ids));
});
await Check("drop-upload-and-tabs", async (page, _) =>
{
    await page.CheckAsync("input[value=debug]");
    await page.EvaluateAsync("""
    text => {const data=new DataTransfer(); data.items.add(new File([text], 'dropped.dub', {type:'text/plain'})); document.getElementById('dropzone').dispatchEvent(new DragEvent('drop',{bubbles:true,dataTransfer:data}));}
    """, tiny);
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent === 'dropped.dub'");
    await page.ClickAsync("#run"); await Status(page, "Paused");
    if (await page.Locator("input[value=full]").IsEnabledAsync() || await page.Locator("#file").IsEnabledAsync()) throw new Exception("Active job settings remain editable");
    await page.ClickAsync("#punchTab");
    if (!await page.Locator("#punchPane").IsVisibleAsync()) throw new Exception("Punch tab not visible");
    await page.PressAsync("#punchTab", "ArrowLeft");
    await page.WaitForFunctionAsync("document.getElementById('panelTab').getAttribute('aria-selected') === 'true'");
    await page.Keyboard.PressAsync("ArrowLeft");
    await page.WaitForFunctionAsync("document.getElementById('printTab').getAttribute('aria-selected') === 'true'");
});
await Check("parallel-source-jobs", async (first, _) =>
{
    await using var secondContext = await browser.NewContextAsync(new() { Locale = "en-US" });
    await using var thirdContext = await browser.NewContextAsync(new() { Locale = "en-US" });
    var others = await Task.WhenAll(Open(secondContext), Open(thirdContext));
    var pages = new[] { first, others[0], others[1] };
    var programs = new[] { ("examples/fortran.dub", "Hello, World!", "HELLO, WORLD1!"),
        ("examples/forex.dub", "Hello, World!", "HELLO, WORLD2!"), ("examples/b/hello.dub", "Hello, B!", "HELLO, WORLD3!") };
    await Task.WhenAll(pages.Select(async (page, i) =>
    {
        var (path, original, marker) = programs[i];
        await Upload(page, File.ReadAllText(path).Replace(original, marker), Path.GetFileName(path));
        await page.CheckAsync("input[value=full]");
    }));
    await Task.WhenAll(pages.Select(p => p.ClickAsync("#run")));
    await Task.WhenAll(pages.Select(async (p, i) =>
    {
        try { await Status(p, "Completed"); }
        catch
        {
            string details = await p.EvaluateAsync<string>("JSON.stringify({status:document.getElementById('status').textContent,error:document.getElementById('error').textContent,output:document.getElementById('printOutput').textContent})");
            Console.WriteLine("PARALLEL FAILURE " + i + " " + details);
            throw;
        }
    }));
    for (int i = 0; i < pages.Length; i++)
    {
        string text = await GuestOutput(pages[i]);
        await File.WriteAllTextAsync(Path.Combine(output, $"parallel-session-{i + 1}.txt"), text);
        if (!text.Split('\n').Any(line => line.Trim().Equals(programs[i].Item3, StringComparison.OrdinalIgnoreCase)))
            throw new Exception("Missing output from session " + i + ": " + text[^Math.Min(text.Length, 400)..]);
        for (int j = 0; j < pages.Length; j++)
            if (i != j && text.Contains(programs[j].Item3, StringComparison.OrdinalIgnoreCase)) throw new Exception("Sessions share output");
    }
});
await Check("running-session-isolation", async (first, _) =>
{
    await using var secondContext = await browser.NewContextAsync(new() { Locale = "en-US" });
    var second = await Open(secondContext);
    await Task.WhenAll(new[] { first, second }.Select(async page =>
    {
        await Upload(page, loop);
        await page.CheckAsync("input[value=full]");
        await page.CheckAsync("#autoRefresh");
        await page.FillAsync("#instructionLimit", "1000000000");
        await page.ClickAsync("#run"); await Status(page, "Running");
    }));
    await Task.WhenAll(new[] { first, second }.Select(p => p.WaitForFunctionAsync("parseInt(document.getElementById('instructionCount').textContent)>10")));
    await first.ClickAsync("#pause"); await Status(first, "Paused");
    await Task.Delay(100);
    await first.ClickAsync("#inspect");
    await first.WaitForFunctionAsync("parseInt(document.getElementById('instructionCount').textContent)>0");
    string pausedCount = await first.Locator("#instructionCount").InnerTextAsync();
    await second.ClickAsync("#inspect");
    await second.WaitForFunctionAsync("parseInt(document.getElementById('instructionCount').textContent)>0");
    long runningCount = long.Parse((await second.Locator("#instructionCount").InnerTextAsync()).Split(' ')[0]);
    await Task.Delay(100);
    await second.ClickAsync("#inspect");
    await second.WaitForFunctionAsync("count=>parseInt(document.getElementById('instructionCount').textContent)>count", runningCount);
    await first.ClickAsync("#inspect");
    if (await first.Locator("#instructionCount").InnerTextAsync() != pausedCount) throw new Exception("Paused machine kept executing");
    await first.ClickAsync("#stop"); await Status(first, "Halted");
    if (await second.Locator("#status").InnerTextAsync() != "Running") throw new Exception("Stopping one session stopped another");
    await second.ClickAsync("#stop"); await Status(second, "Halted");
});
await Check("large-upload", async (page, _) =>
{
    await page.CheckAsync("input[value=debug]");
    string text = new string(' ', 10_000_000 - tiny.Length - 1) + "\n" + tiny;
    await Upload(page, text, "large.dub");
    string id = await page.EvaluateAsync<string>("window.__sessionId");
    var saved = await File.ReadAllBytesAsync(Path.Combine(RepositoryPaths.WebSessionsDirectory, id, "job.dub"));
    if (!saved.SequenceEqual(Encoding.UTF8.GetBytes(text))) throw new Exception("Uploaded contents differ");
    await page.ClickAsync("#run"); await Status(page, "Paused");
});
foreach (string mode in new[] { "full", "debug" })
    await Check("live-updates-" + mode, async (page, _) =>
    {
        string job = Raw([Asm("utm 1(1), ita 1"), Asm("atx 1004, uj 1000"), 0UL, 0UL, 0UL]);
        await Upload(page, job);
        await page.CheckAsync("input[value=" + mode + "]");
        await page.CheckAsync("#autoRefresh");
        await page.FillAsync("#instructionLimit", "1000000000");
        await page.ClickAsync("#run");
        if (mode == "debug") { await Status(page, "Paused"); await page.ClickAsync("#resume"); }
        await Status(page, "Running");
        await page.FillAsync("#address", "1004"); await page.ClickAsync("#inspect");
        await page.WaitForFunctionAsync("window.__events.filter(e=>e.type==='memory' && e.data.words[0].address === '1004').length>=5");
        var measurements = await page.EvaluateAsync<JsonElement>("""
        (()=>{const e=window.__events.filter(e=>e.type==='memory'&&e.data.words[0].address==='1004').slice(-4);return {intervals:e.slice(1).map((v,i)=>v.at-e[i].at),values:e.map(v=>v.data.words[0].hex)}})()
        """);
        var intervals = measurements.GetProperty("intervals").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        if (intervals.Average() is < 800 or > 1800) throw new Exception("Unexpected refresh interval: " + measurements);
        if (measurements.GetProperty("values").EnumerateArray().Select(x => x.GetString()).Distinct().Count() < 2)
            throw new Exception("Memory is not changing during execution");
        await page.ClickAsync("#pause"); await Status(page, "Paused");
        int count = await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='memory').length");
        await Task.Delay(700);
        if (await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='memory').length") > count + 1)
            throw new Exception("Polling continues while paused");
        await page.ClickAsync("#stop"); await Status(page, "Halted");
        Console.WriteLine("REFRESH " + mode + " " + measurements);
    });
await Check("auto-refresh-toggle", async (page, _) =>
{
    if (await page.IsCheckedAsync("#autoRefresh")) throw new Exception("Auto-refresh should default to off");
    string job = Raw(new[] { Asm("xta 1002, *61 77777"), Asm("uj 1001"), 515UL }.Concat(Bytes("M0,0\nD100,100\n")));
    await Upload(page, job);
    await page.CheckAsync("input[value=full]"); await page.FillAsync("#instructionLimit", "0");
    await page.ClickAsync("#plotterTab"); await page.ClickAsync("#run"); await Status(page, "Running");
    await page.WaitForFunctionAsync("Number(document.getElementById('plotterCanvas').dataset.segments)>0");
    await Task.Delay(650);
    if (await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='memory'||e.type==='registers').length") != 0)
        throw new Exception("Machine snapshots continue with auto-refresh off");
    await page.CheckAsync("#autoRefresh");
    await page.WaitForFunctionAsync("window.__events.filter(e=>e.type==='memory').length>=2");
    await page.UncheckAsync("#autoRefresh"); await Task.Delay(150);
    int count = await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='memory').length");
    await Task.Delay(700);
    if (await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='memory').length") != count)
        throw new Exception("Auto-refresh did not stop");
    await page.ClickAsync("#inspect");
    await page.WaitForFunctionAsync("count=>window.__events.filter(e=>e.type==='memory').length>count", count);
    await page.ClickAsync("#stop"); await Status(page, "Halted");
});
await Check("execution-throughput", async (page, _) =>
{
    await Upload(page, loop);
    var timings = new List<object>();
    foreach (string mode in new[] { "full", "debug" })
        foreach (bool refresh in new[] { false, true })
        {
            await page.CheckAsync("input[value=" + mode + "]");
            await page.Locator("#autoRefresh").SetCheckedAsync(refresh);
            await page.FillAsync("#instructionLimit", "10000000");
            await page.ClickAsync("#run");
            if (mode == "debug") { await Status(page, "Paused"); await page.ClickAsync("#resume"); }
            await Status(page, "Failed");
            if (!(await page.Locator("#instructionCount").TextContentAsync())!.StartsWith("10000000 "))
                throw new Exception("Instruction count changed on the fast execution path");
            var elapsed = await page.EvaluateAsync<double>("(()=>{const end=window.__events.findLast(e=>e.type==='completed');const start=window.__events.findLast(e=>e.type==='state'&&e.data.status==='Running');return (end.at-start.at)/1000})()");
            var sample = new { mode, refresh, seconds = elapsed, millionInstructionsPerSecond = 10 / elapsed };
            timings.Add(sample);
            Console.WriteLine("THROUGHPUT " + JsonSerializer.Serialize(sample));
        }
    await File.WriteAllTextAsync(Path.Combine(output, "throughput.json"), JsonSerializer.Serialize(timings, new JsonSerializerOptions { WriteIndented = true }));
});
await Check("guest-clock-checkbox", async (page, _) =>
{
    string[] program = ["*50 70210, atx 102", "vtm 77760(2), ntr 6", "vtm 60000(1), utc",
        "ntr 6, vlm 4(1)", "vlm 3(2), *50 70077", "atx 100, *50 70210", "atx 101, stop"];
    await Upload(page, Raw(program.Select(Asm), 1));
    await page.CheckAsync("#guestClock"); await page.CheckAsync("input[value=full]");
    await page.ClickAsync("#run"); await Status(page, "Completed");
    await page.FillAsync("#address", "100"); await page.ClickAsync("#inspect");
    string expected = Convert.ToString((long)Besm6.Architecture.Numerics.Word48.FromDouble(.04).Value, 8).PadLeft(16, '0');
    await page.WaitForFunctionAsync("expected=>document.getElementById('memory').textContent.startsWith('00100  '+expected)", expected);
});
await Check("live-punch-without-state-refresh", async (page, _) =>
{
    var job = Raw(new[] { Asm("*71 1002"), Asm("uj 1001"), (1UL << 39) | (515UL << 24) | 538UL }
        .Concat(Enumerable.Range(0, 24).Select(i => (ulong)i * 7)));
    await Upload(page, job); await page.CheckAsync("input[value=full]");
    await page.FillAsync("#instructionLimit", "1000000000");
    await page.ClickAsync("#run"); await Status(page, "Running");
    await page.WaitForFunctionAsync("document.getElementById('punchOutput').textContent.length>0");
    if (await page.Locator("#status").TextContentAsync() != "Running") throw new Exception("Punch output arrived only at completion");
    if (await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='registers'||e.type==='memory').length") != 0)
        throw new Exception("Device polling includes machine state");
    await page.ClickAsync("#stop"); await Status(page, "Halted");
});
foreach (string type in new[] { "watanabe", "tektronix", "calcomp" })
    await Check("plotter-" + type, async (page, _) =>
    {
        string tekPoint(int x, int y) => new(new[] { (char)(32 | (y >> 5)), (char)(96 | (y & 31)), (char)(32 | (x >> 5)), (char)(64 | (x & 31)) });
        string data = type == "watanabe" ? "M0,0\nD100,0\nD100,100\n" : "\u001d" + tekPoint(0, 0) + tekPoint(100, 100) + tekPoint(200, 0);
        string job = type == "calcomp"
            ? Raw([Asm("xta 1003, *57 2"), Asm("xta 1004, *57 2"), Asm("stop"), 10UL, 18UL])
            : Raw(new[] { Asm("xta 1002, *61 77777"), Asm("stop"), 515UL | (type == "tektronix" ? 0x300UL << 36 : 0UL) }.Concat(Bytes(data)));
        await Upload(page, job, type + ".dub"); await page.CheckAsync("input[value=full]");
        await page.ClickAsync("#run"); await Status(page, "Completed"); await page.ClickAsync("#plotterTab");
        await page.Locator("#plotterPane.show").WaitForAsync();
        await page.WaitForFunctionAsync("document.getElementById('plotterCanvas').dataset.segments === '2'");
        if (await page.Locator("#plotterType").InputValueAsync() != type) throw new Exception("Wrong plotter type selected");
        bool drawing = await page.EvaluateAsync<bool>("(()=>{const c=document.getElementById('plotterCanvas');const p=c.getContext('2d').getImageData(0,0,c.width,c.height).data;return p.some((v,i)=>i%4!==3&&v<100)})()");
        if (!drawing) throw new Exception("Canvas is blank");
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, "plotter-" + type + ".png"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
    });
foreach (string name in new[] { "watanabe", "calcomp", "tektronix", "cardioide" })
    await Check("grafor-" + name, async (page, _) =>
    {
        await Upload(page, File.ReadAllText("examples/grafor/" + name + ".dub"), name + ".dub");
        await page.CheckAsync("input[value=full]");
        await page.FillAsync("#instructionLimit", "100000000");
        await page.ClickAsync("#run");
        await page.WaitForFunctionAsync("['Completed','Failed'].includes(document.getElementById('status').textContent)", null, new() { Timeout = 60000 });
        await File.WriteAllTextAsync(Path.Combine(output, "grafor-" + name + ".txt"), await GuestOutput(page));
        await page.ClickAsync("#plotterTab");
        await page.Locator("#plotterPane.show").WaitForAsync();
        Console.WriteLine("GRAFOR " + name + " " + await page.EvaluateAsync<string>("JSON.stringify({status:document.getElementById('status').textContent,bytes:document.getElementById('plotterInfo').textContent,segments:document.getElementById('plotterCanvas').dataset.segments,raw:document.getElementById('plotterRaw').textContent.slice(0,300)})"));
        if (await page.Locator("#status").TextContentAsync() != "Completed") throw new Exception("GRAFOR job failed");
        await page.WaitForFunctionAsync("Number(document.getElementById('plotterCanvas').dataset.segments)>20");
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, "grafor-" + name + ".png"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
    });
await Check("libpunch", async (page, _) =>
{
    await Upload(page, File.ReadAllText("examples/libpunch.dub"), "libpunch.dub");
    await page.CheckAsync("input[value=full]");
    await page.FillAsync("#instructionLimit", "100000000");
    await page.ClickAsync("#run"); await Status(page, "Completed");
    await page.ClickAsync("#punchTab");
    await page.Locator("#punchPane.show").WaitForAsync();
    string cards = await page.Locator("#punchOutput").TextContentAsync() ?? "";
    if (!cards.Any(c => c > 0x2800 && c <= 0x28ff)) throw new Exception("LIBPUNCH produced no punched holes");
    var rows = cards.Split('\n').Where(line => line.Length > 0).ToArray();
    if (rows.Length % 3 != 0 || rows.Any(row => row.Length != 40)) throw new Exception("Invalid punch card dimensions");
    string id = await page.EvaluateAsync<string>("window.__sessionId");
    await using var stream = new FileStream(Path.Combine(RepositoryPaths.WebSessionsDirectory, id, "punch.out"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    using var reader = new StreamReader(stream);
    string diskOutput = await reader.ReadToEndAsync();
    if (cards != diskOutput) throw new Exception("Punch output differs from device file");
    Console.WriteLine("LIBPUNCH cards: " + rows.Length / 3);
    await page.ScreenshotAsync(new() { Path = Path.Combine(output, "libpunch.png"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
});
await Check("terminal-and-storage", async (page, _) =>
{
    string job = Raw(new[] { Asm("*71 1002"), Asm("stop"), (4UL << 39) | (515UL << 24) }.Concat(Bytes("HI")));
    await Upload(page, job); await page.CheckAsync("input[value=full]");
    await page.ClickAsync("#run"); await Status(page, "Completed");
    await page.ClickAsync("#terminalTab");
    if ((await page.Locator("#terminalOutput").InnerTextAsync()).Trim() != "HI") throw new Exception("Terminal has no output");
    if (!string.IsNullOrEmpty(await page.Locator("#printOutput").InnerTextAsync())) throw new Exception("Terminal output also went to printer");
    await page.ClickAsync("#storageTab");
    if (!(await page.Locator("#storageMounts").InnerTextAsync()).Contains("Drum") || !(await page.Locator("#storageFiles").InnerTextAsync()).Contains("job.dub"))
        throw new Exception("Missing mounted devices or session files");
});
await Check("punch-device", async (page, _) =>
{
    var job = Raw(new[] { Asm("*71 1002"), Asm("stop"), (1UL << 39) | (515UL << 24) | 538UL }.Concat(Enumerable.Range(0,24).Select(i=>(ulong)i*7)));
    await Upload(page, job); await page.CheckAsync("input[value=full]");
    string? previous = null;
    for (int run = 0; run < 2; run++)
    {
        await page.ClickAsync("#run"); await Status(page, "Completed"); await page.ClickAsync("#punchTab");
        string text = await page.Locator("#punchOutput").InnerTextAsync();
        if (text.Length == 0 || (previous is not null && previous != text)) throw new Exception("Punch output is missing or stale");
        previous = text;
    }
});
await Check("upload-validation", async (page, _) =>
{
    await page.CheckAsync("input[value=debug]");
    foreach (var (name, content) in new[] { ("bad.txt", new byte[] { 1 }), ("empty.dub", Array.Empty<byte>()), ("too-large.dub", new byte[10_000_001]) })
    {
        await page.Locator("#file").SetInputFilesAsync(new FilePayload { Name = name, MimeType = "text/plain", Buffer = content });
        await page.WaitForFunctionAsync("document.getElementById('fileName').textContent === 'No valid job selected'");
        if (await page.Locator("#run").IsEnabledAsync()) throw new Exception("Invalid upload can be run: " + name);
    }
    await Upload(page); await page.ClickAsync("#run"); await Status(page, "Paused");
});
await Check("statistics-checkbox", async (page, _) =>
{
    await Upload(page); await page.CheckAsync("input[value=full]"); await page.CheckAsync("#statistics");
    await page.ClickAsync("#run"); await Status(page, "Completed");
    await page.Locator("#statisticsPanel").WaitForAsync();
    if (!(await page.Locator("#statisticsOutput").InnerTextAsync()).Contains("MIPS")) throw new Exception("Missing statistics report");
    if (await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='statistics').length") != 1) throw new Exception("Statistics event missing");
    await page.UncheckAsync("#statistics"); await page.ClickAsync("#run"); await Status(page, "Completed");
    if (await page.Locator("#statisticsPanel").IsVisibleAsync()) throw new Exception("Statistics remain visible with collection off");
    if (await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='statistics').length") != 1) throw new Exception("Statistics collected with checkbox off");
});
await Check("reset-button", async (page, _) =>
{
    await Upload(page, loop); await page.CheckAsync("input[value=full]"); await page.FillAsync("#instructionLimit", "1000000000");
    await page.ClickAsync("#run"); await Status(page, "Running"); await page.ClickAsync("#reset"); await Status(page, "Idle");
    if (await page.Locator("#instructionCount").TextContentAsync() != "0 instructions") throw new Exception("Reset kept instruction count");
    if (await page.Locator("#run").IsDisabledAsync()) throw new Exception("Reset lost uploaded job");
    if (await page.Locator("#fileName").TextContentAsync() != "smoke.dub") throw new Exception("Reset lost filename");
    if (!(await page.Locator("#memory").TextContentAsync())!.Split('\n').All(line=>line.Split(' ',StringSplitOptions.RemoveEmptyEntries)[1]=="0000000000000000")) throw new Exception("Reset kept memory");
    await page.CheckAsync("input[value=debug]"); await page.ClickAsync("#run"); await Status(page, "Paused");
    await page.ClickAsync("#reset"); await Status(page, "Idle");
});
await Check("number-bases", async (page, _) =>
{
    await page.CheckAsync("input[value=debug]");
    const ulong value = 0xFEDCBA987654;
    await Upload(page, Raw([Asm("xta 1002"), Asm("stop"), value])); await page.ClickAsync("#run"); await Status(page, "Paused");
    await page.ClickAsync("#step"); await Status(page, "Paused");
    await page.FillAsync("#address", "1002"); await page.ClickAsync("#inspect");
    await page.WaitForFunctionAsync("document.getElementById('memory').textContent.startsWith('01002')");
    foreach (int radix in new[] { 8, 10, 16, 8 })
    {
        await page.SelectOptionAsync("#numberBase", radix.ToString());
        string formatted = Convert.ToString((long)value, radix).ToUpperInvariant();
        if (radix != 10) formatted = formatted.PadLeft(radix == 8 ? 16 : 12, '0');
        string register = await page.EvaluateAsync<string>("[...document.querySelectorAll('#registers .register')].find(e=>e.querySelector('dt').textContent==='A').querySelector('dd').textContent");
        if (register != formatted) throw new Exception("48-bit value lost precision in radix " + radix);
        if (await page.Locator("#address").InputValueAsync() != Convert.ToString(514, radix).ToUpperInvariant()) throw new Exception("Address changed while switching radix");
        if (!(await page.Locator("#memory").TextContentAsync())!.Split('\n')[0].Split(' ',StringSplitOptions.RemoveEmptyEntries)[1].Equals(formatted)) throw new Exception("Memory radix mismatch");
        await page.ClickAsync("#inspect");
    }
    await page.SelectOptionAsync("#numberBase", "16"); await page.FillAsync("#address", "8000"); await page.ClickAsync("#inspect");
    await page.WaitForFunctionAsync("document.getElementById('error').textContent.includes('7FFF')");
});
await Check("braille-font", async (page, _) =>
{
    await page.ClickAsync("#punchTab"); await page.Locator("#punchPane.show").WaitForAsync();
    var metrics = await page.EvaluateAsync<JsonElement>("""
    async()=>{await document.fonts.load('20px "BESM6 Braille"','\u2800\u28ff');const c=document.createElement('canvas').getContext('2d');c.font='20px "BESM6 Braille"';const widths=Array.from({length:256},(_,i)=>c.measureText(String.fromCharCode(0x2800+i)).width);return {loaded:document.fonts.check('20px "BESM6 Braille"','\u2800\u28ff'),min:Math.min(...widths),max:Math.max(...widths)}}
    """);
    if (!metrics.GetProperty("loaded").GetBoolean() || Math.Abs(metrics.GetProperty("max").GetDouble()-metrics.GetProperty("min").GetDouble()) > .01) throw new Exception("Braille cells have different widths: " + metrics);
    await page.EvaluateAsync("document.getElementById('punchOutput').textContent=Array.from({length:256},(_,i)=>String.fromCharCode(0x2800+i)+(i%40===39?'\\n':'')).join('')");
    await page.ScreenshotAsync(new() { Path=Path.Combine(output,"braille-font.png"), FullPage=true });
});
await Check("card-generator", async (page, _) =>
{
    await page.ClickAsync("#cardTab"); await page.Locator("#cardPane.show").WaitForAsync();
    await page.WaitForFunctionAsync("!document.getElementById('cardText').disabled");
    foreach (var encoding in new[] { "ibm", "upp" })
    {
        await page.SelectOptionAsync("#cardEncoding", encoding);
        const string text = "ABCДЖ⑩◊¬␣";
        await page.FillAsync("#cardText", text);
        var expected = Besm6.Runtime.Devices.PunchCardCodec.Encode(text, encoding == "ibm" ? Besm6.Runtime.Devices.PunchCardEncoding.Ibm : Besm6.Runtime.Devices.PunchCardEncoding.Upp);
        var actual = await page.EvaluateAsync<int[]>("[...document.querySelectorAll('.card-cell[aria-pressed=true]')].map(e=>Number(e.dataset.index))");
        var wanted = Enumerable.Range(0,960).Where(i=>expected.IsPunched(i/80,i%80)).ToArray();
        if (!actual.SequenceEqual(wanted)) throw new Exception("Generator differs from runtime codec: " + encoding);
    }
    await page.SelectOptionAsync("#cardEncoding", "ibm"); await page.ClickAsync("#cardClear");
    await page.Locator(".card-cell[data-index='0']").ClickAsync();
    if (await page.Locator("#cardText").InputValueAsync() != "×") throw new Exception("Click did not decode IBM column");
    await page.ClickAsync("#cardClear");
    foreach (int index in new[] {160,720,800}) await page.Locator($".card-cell[data-index='{index}']").ClickAsync();
    if (await page.Locator("#cardText").InputValueAsync() != "⑩") throw new Exception("Decimal exponent column is wrong");
    await page.SelectOptionAsync("#cardEncoding", "upp"); await page.ClickAsync("#cardClear");
    await page.Locator(".card-cell[data-index='2']").ClickAsync();
    if (await page.Locator("#cardText").InputValueAsync() != "A") throw new Exception("Click did not decode UPP byte");
    await page.Locator(".card-cell[data-index='7']").ClickAsync();
    if (!(await page.Locator("#cardMessage").TextContentAsync())!.Contains("parity", StringComparison.OrdinalIgnoreCase)) throw new Exception("Parity errors are not detected");
    await page.ClickAsync("#cardClear"); await page.SelectOptionAsync("#cardEncoding", "ibm"); await page.FillAsync("#cardText", "A");
    var dimensions = await page.EvaluateAsync<JsonElement>("""
    (()=>{const s=document.querySelector('#cardPreview svg'), h=s.querySelector('[data-holes] rect'), n=[...s.querySelectorAll('text')].filter(e=>e.textContent==='80');return {width:s.getAttribute('width'),height:s.getAttribute('height'),viewBox:s.getAttribute('viewBox'),cut:s.querySelector('polygon').getAttribute('points'),x:h.getAttribute('x'),y:h.getAttribute('y'),hw:h.getAttribute('width'),hh:h.getAttribute('height'),cells:s.querySelectorAll('.card-cell').length,columnY:n[0].getAttribute('y')}})()
    """);
    if (dimensions.GetProperty("width").GetString() != "187.325mm" || dimensions.GetProperty("height").GetString() != "82.55mm" || dimensions.GetProperty("cells").GetInt32()!=960
        || dimensions.GetProperty("x").GetString()!="4.5466" || dimensions.GetProperty("y").GetString()!="4.7625" || dimensions.GetProperty("hw").GetString()!="1.397" || dimensions.GetProperty("hh").GetString()!="3.175") throw new Exception("Incorrect physical geometry: " + dimensions);
    await page.FillAsync("#cardText", "      A=B+3");
    var svgTask = page.WaitForDownloadAsync(); await page.ClickAsync("#cardSvg"); var svgFile=await svgTask;
    string svgPath=Path.Combine(output,"generated-card.svg"); await svgFile.SaveAsAsync(svgPath);
    string svg=await File.ReadAllTextAsync(svgPath);
    if (svg.Contains("data-editor") || !svg.Contains("187.325mm")) throw new Exception("Editor controls leaked into exported SVG");
    var pngTask=page.WaitForDownloadAsync(); await page.ClickAsync("#cardPng"); var pngFile=await pngTask;
    string pngPath=Path.Combine(output,"generated-card.png"); await pngFile.SaveAsAsync(pngPath);
    byte[] png=await File.ReadAllBytesAsync(pngPath);
    uint BigEndian(int at)=>System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at,4));
    if (BigEndian(16)!=4425 || BigEndian(20)!=1950) throw new Exception("PNG is not 600 dpi size");
    int densityCount=0;
    for (int offset=8; offset<png.Length; offset+=checked((int)BigEndian(offset)+12))
        if (Encoding.ASCII.GetString(png,offset+4,4)=="pHYs") { densityCount++; if (BigEndian(offset+8)!=23622 || BigEndian(offset+12)!=23622) throw new Exception("Wrong PNG density"); }
    if (densityCount!=1) throw new Exception("Missing or duplicate PNG density metadata");
    await page.ScreenshotAsync(new() { Path=Path.Combine(output,"card-generator.png"), FullPage=true, Animations=ScreenshotAnimations.Disabled });
});
await Check("cli-performance-parity", async (page, _) =>
{
    string configuration=Environment.GetEnvironmentVariable("BESM6_WEB_BUILD_CONFIGURATION") ?? "Debug";
    string cli=Path.GetFullPath($"src/Besm6.Cli/bin/{configuration}/net8.0/besm6.dll");
    if (!File.Exists(cli)) throw new Exception("Build the CLI in the same configuration: " + configuration);
    var comparisons=new List<object>();
    foreach (var (name, text) in new[] { ("loop",loop), ("fortran",File.ReadAllText("examples/fortran.dub")) })
    {
        string directory=Path.Combine(output,"cli-parity-"+name+"-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        string job=Path.Combine(directory,"job.dub"); await File.WriteAllTextAsync(job,text);
        var start=new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory=directory, RedirectStandardOutput=true, RedirectStandardError=true, UseShellExecute=false, CreateNoWindow=true };
        foreach(string arg in new[] {cli,"run",job,"--limit","10000000","--stats","--speed","max"}) start.ArgumentList.Add(arg);
        using var process=System.Diagnostics.Process.Start(start)!;
        var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(); string outputText=await stdout; await stderr;
        string json=outputText.Split('\n').Single(line=>line.StartsWith("Execution stats: "))[17..];
        var consoleStatistics=JsonDocument.Parse(json).RootElement.GetProperty("statistics").Clone();
        await Upload(page,text,name+".dub"); await page.CheckAsync("input[value=full]"); await page.CheckAsync("#statistics"); await page.UncheckAsync("#autoRefresh");
        await page.FillAsync("#instructionLimit","10000000"); await page.ClickAsync("#run");
        await page.WaitForFunctionAsync("['Completed','Failed'].includes(document.getElementById('status').textContent)");
        var web=await page.EvaluateAsync<JsonElement>("window.__events.findLast(e=>e.type==='statistics').data");
        if (web.GetProperty("completedInstructions").GetInt64()!=consoleStatistics.GetProperty("completedInstructions").GetInt64()
            || web.GetProperty("modelCycles").GetInt64()!=consoleStatistics.GetProperty("modelCycles").GetInt64()) throw new Exception("CLI and web executed different workloads");
        double cliSeconds=consoleStatistics.GetProperty("elapsedSeconds").GetDouble(), webSeconds=web.GetProperty("elapsedSeconds").GetDouble();
        var sample=new {name,configuration,cliSeconds,webSeconds,ratio=webSeconds/cliSeconds,instructions=web.GetProperty("completedInstructions").GetInt64()};
        comparisons.Add(sample); Console.WriteLine("CLI PARITY "+JsonSerializer.Serialize(sample));
        await page.ClickAsync("#reset"); await Status(page,"Idle");
    }
    await File.WriteAllTextAsync(Path.Combine(output,"cli-performance-parity.json"),JsonSerializer.Serialize(comparisons,new JsonSerializerOptions {WriteIndented=true}));
});
await Check("lamp-panel-performance", async (page, context) =>
{
    page.SetDefaultTimeout(120000);
    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"web-jobs/dhrystone-max.json\"]')");
    await page.SelectOptionAsync("#exampleSelect", "web-jobs/dhrystone-max.json");
    await page.ClickAsync("#exampleLoad");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='web-jobs/dhrystone-max.json' && !document.getElementById('run').disabled");
    var samples = new List<object>();
    var medians = new Dictionary<string, double>();
    long? expectedInstructions = null, expectedCycles = null;
    foreach (string view in new[] { "printer", "panel", "mirror" })
    {
        await page.Locator("#autoRefresh").SetCheckedAsync(view == "panel");
        await page.ClickAsync(view == "panel" ? "#panelTab" : "#printTab");
        IPage? mirror = null;
        if (view == "mirror")
        {
            string href = await page.Locator("#panelVisualize").GetAttributeAsync("href") ?? "";
            mirror = await context.NewPageAsync();
            await mirror.GotoAsync(new Uri(new Uri(simulatorUrl), href).ToString());
            await mirror.WaitForFunctionAsync("document.querySelectorAll('.lamp-rack').length===4");
        }
        try
        {
            var timings = new List<double>();
            for (int repeat = 0; repeat < 3; repeat++)
            {
                int previous = await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='statistics').length");
                await page.ClickAsync("#run"); await Status(page, "Completed");
                await page.WaitForFunctionAsync("previous=>window.__events.filter(e=>e.type==='statistics').length>previous", previous);
                var statistics = await page.EvaluateAsync<JsonElement>("window.__events.findLast(e=>e.type==='statistics').data");
                long instructions = statistics.GetProperty("completedInstructions").GetInt64();
                long cycles = statistics.GetProperty("modelCycles").GetInt64();
                expectedInstructions ??= instructions; expectedCycles ??= cycles;
                if (instructions != expectedInstructions || cycles != expectedCycles)
                    throw new Exception("Panel changed the benchmark workload");
                string text = await GuestOutput(page);
                if (!text.Contains("ALL 18 CONTROL VALUES MATCH") || !text.Contains("ALL 4 STRING VALUES MATCH: YES"))
                    throw new Exception("Dhrystone control values failed");
                double seconds = statistics.GetProperty("elapsedSeconds").GetDouble();
                timings.Add(seconds);
                samples.Add(new { view, repeat, seconds, instructions, cycles });
                Console.WriteLine($"PANEL PERFORMANCE {view} #{repeat + 1}: {seconds:F4}s / {instructions} instructions");
            }
            medians[view] = timings.Order().ElementAt(1);
        }
        finally { if (mirror is not null) await mirror.CloseAsync(); }
    }
    await File.WriteAllTextAsync(Path.Combine(output, "lamp-panel-performance.json"),
        JsonSerializer.Serialize(new { url = simulatorUrl, medians, samples }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine("PANEL PERFORMANCE MEDIANS " + JsonSerializer.Serialize(medians));
});
await Check("dhrystone-modes", async (page, _) =>
{
    page.SetDefaultTimeout(120000);
    string configuration=Environment.GetEnvironmentVariable("BESM6_WEB_BUILD_CONFIGURATION") ?? "Release";
    var samples=new List<object>(); var webMax=new List<double>(); var cliMax=new List<double>();
    long? expectedInstructions=null; long? expectedCycles=null;
    async Task Run(string preset, bool refresh=false, bool decode=false)
    {
        await page.ClickAsync("#examplesTab");
        await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"web-jobs/dhrystone-max.json\"]')");
        await page.SelectOptionAsync("#exampleSelect", "web-jobs/dhrystone-"+preset+".json");
        await page.ClickAsync("#exampleLoad");
        await page.WaitForFunctionAsync("name=>document.getElementById('fileName').textContent===name", "web-jobs/dhrystone-"+preset+".json");
        if(await page.Locator("#machineModel").InputValueAsync()!="dubna" || await page.Locator("#autoRefresh").IsCheckedAsync()) throw new Exception("Preset settings were not applied");
        if(refresh) await page.CheckAsync("#autoRefresh");
        if(decode) await page.CheckAsync("#decodeMemory");
        await page.ClickAsync("#run");
        if(preset=="debug") { await Status(page,"Paused"); await page.ClickAsync("#resume"); }
        await Status(page,"Completed");
        await page.WaitForFunctionAsync("/BAD CONTROL VALUES=\\s+0\\s+ALL 18 CONTROL VALUES MATCH/.test(document.getElementById('printOutput').textContent) && /GUEST DMIPS:\\s+\\d+\\.\\d+/.test(document.getElementById('printOutput').textContent)");
        string text=await GuestOutput(page);
        string resultText=text[text.LastIndexOf("RUNNING     5000 PASSES",StringComparison.Ordinal)..];
        if(!resultText.Contains("ALL 18 CONTROL VALUES MATCH") || !resultText.Contains("ALL 4 STRING VALUES MATCH: YES") || !resultText.Contains("GUEST DMIPS:") || resultText.Contains("DMIPS UNAVAILABLE")) throw new Exception("Dhrystone controls or timer failed: "+resultText);
        var statistics=await page.EvaluateAsync<JsonElement>("window.__events.findLast(e=>e.type==='statistics').data");
        long instructions=statistics.GetProperty("completedInstructions").GetInt64(), cycles=statistics.GetProperty("modelCycles").GetInt64();
        // Original uses the statistical guest clock; formatting different elapsed times can execute different instructions.
        // Full/Debug/refresh comparisons use the same max clock and must keep identical work.
        if(preset is "max" or "debug") {
            expectedInstructions ??= instructions; expectedCycles ??= cycles;
            if(instructions!=expectedInstructions || cycles!=expectedCycles) throw new Exception("Mode changed Dhrystone workload");
        }
        double seconds=statistics.GetProperty("elapsedSeconds").GetDouble();
        if(preset=="max" && !refresh) webMax.Add(seconds);
        samples.Add(new{preset,refresh,decode,statistics}); Console.WriteLine($"DHRYSTONE {preset} refresh={refresh} decode={decode}: {seconds:F4}s / {instructions} instructions");
        await File.WriteAllTextAsync(Path.Combine(output,$"dhrystone-{preset}-{refresh}-{decode}.txt"),text);
        await page.ClickAsync("#reset"); await Status(page,"Idle");
    }
    await Run("max"); await Run("original"); await Run("virtual"); await Run("debug");
    await Run("max",true); await Run("max",true,true); await Run("max"); await Run("max");
    string cli=Path.GetFullPath($"src/Besm6.Cli/bin/{configuration}/net8.0/besm6.dll");
    for(int repeat=0;repeat<3;repeat++) {
        string directory=Path.Combine(output,"dhrystone-cli-"+repeat); Directory.CreateDirectory(directory);
        var start=new System.Diagnostics.ProcessStartInfo("dotnet"){WorkingDirectory=directory,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true};
        foreach(string arg in new[]{cli,"run",Path.GetFullPath("examples/dhrystone-forex.dub"),"--speed","max","--guest-clock","--stats","--limit","1000000000"}) start.ArgumentList.Add(arg);
        using var process=System.Diagnostics.Process.Start(start)!; var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(); string text=await stdout; string diagnostic=await stderr;
        await File.WriteAllTextAsync(Path.Combine(directory,"output.txt"),text+diagnostic);
        if(process.ExitCode!=0 || !text.Contains("ALL 18 CONTROL VALUES MATCH")) throw new Exception("CLI Dhrystone failed");
        var statistics=JsonDocument.Parse(text.Split('\n').Single(line=>line.StartsWith("Execution stats: "))[17..]).RootElement.GetProperty("statistics").Clone();
        if(statistics.GetProperty("completedInstructions").GetInt64()!=expectedInstructions || statistics.GetProperty("modelCycles").GetInt64()!=expectedCycles) throw new Exception("CLI/web workload mismatch");
        cliMax.Add(statistics.GetProperty("elapsedSeconds").GetDouble()); samples.Add(new{cliRepeat=repeat,statistics});
    }
    double webMedian=webMax.Order().ElementAt(1), cliMedian=cliMax.Order().ElementAt(1);
    await File.WriteAllTextAsync(Path.Combine(output,"dhrystone-modes.json"),JsonSerializer.Serialize(new{configuration,webMedian,cliMedian,ratio=webMedian/cliMedian,samples},new JsonSerializerOptions{WriteIndented=true}));
    Console.WriteLine($"DHRYSTONE PARITY web={webMedian:F4}s cli={cliMedian:F4}s ratio={webMedian/cliMedian:F3}");
    if(webMedian>cliMedian*1.15+0.15) throw new Exception("Dhrystone web slowdown exceeds the performance budget");
    await Upload(page,File.ReadAllText("examples/dhrystone-forex.dub")); await SelectProfile(page, "buffered");
    await page.FillAsync("#instructionLimit", "1000000000");
    await page.ClickAsync("#run"); await Status(page,"Completed");
    await page.WaitForFunctionAsync("/BAD CONTROL VALUES=\\s+0\\s+ALL 18 CONTROL VALUES MATCH/.test(document.getElementById('printOutput').textContent)");
    var buffered=await page.EvaluateAsync<JsonElement>("window.__events.findLast(e=>e.type==='statistics').data");
    if(buffered.GetProperty("completedInstructions").GetInt64()!=expectedInstructions || buffered.GetProperty("modelCycles").GetInt64()!=expectedCycles) throw new Exception("Buffered Dhrystone workload changed");
    await File.WriteAllTextAsync(Path.Combine(output,"dhrystone-buffered.json"),buffered.ToString());
});
await Check("dhrystone-buffered", async (page, _) =>
{
    page.SetDefaultTimeout(120000);
    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"web-jobs/dhrystone-buffered.json\"]')");
    await page.SelectOptionAsync("#exampleSelect","web-jobs/dhrystone-buffered.json"); await page.ClickAsync("#exampleLoad");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='web-jobs/dhrystone-buffered.json' && !document.getElementById('run').disabled");
    if(await page.Locator("#machineModel").InputValueAsync()!="buffered") throw new Exception("Buffered preset did not select its model");
    await page.ClickAsync("#run"); await Status(page,"Completed");
    await page.WaitForFunctionAsync("/BAD CONTROL VALUES=\\s+0\\s+ALL 18 CONTROL VALUES MATCH/.test(document.getElementById('printOutput').textContent) && /GUEST DMIPS:\\s+\\d+\\.\\d+/.test(document.getElementById('printOutput').textContent)");
    var statistics=await page.EvaluateAsync<JsonElement>("window.__events.findLast(e=>e.type==='statistics').data");
    string text=await GuestOutput(page);
    if(!text.Contains("ALL 4 STRING VALUES MATCH: YES") || statistics.GetProperty("completedInstructions").GetInt64()!=24606703 || statistics.GetProperty("modelCycles").GetInt64()!=40618883) throw new Exception("Buffered Dhrystone differs from the verified ordinary Dubna run");
    await File.WriteAllTextAsync(Path.Combine(output,"dhrystone-buffered.json"),statistics.ToString());
    await File.WriteAllTextAsync(Path.Combine(output,"dhrystone-buffered.txt"),text);
    Console.WriteLine("DHRYSTONE BUFFERED "+statistics);
});
await Check("dhrystone-modes-jit", async (page, _) =>
{
    page.SetDefaultTimeout(180000);
    string dhrystone = File.ReadAllText("examples/dhrystone-forex.dub");
    var modes = new[] { "hosted", "dubna", "buffered", "supervisor-functional", "supervisor-hardware", "native" };
    var samples = new List<object>();
    foreach (string mode in modes)
    {
        await Upload(page, dhrystone, $"dhrystone-{mode}.dub");
        await SelectProfile(page, mode);
        await page.CheckAsync("input[value=full]");
        await page.SelectOptionAsync("#speed", "max");
        await page.FillAsync("#instructionLimit", "200000000");
        await page.FillAsync("#wallClockLimit", "0");
        await page.CheckAsync("#guestClock");
        await page.CheckAsync("#statistics");
        await page.CheckAsync("#jit");
        await page.UncheckAsync("#autoRefresh");
        await page.UncheckAsync("#decodeMemory");
        await page.ClickAsync("#run");
        await page.WaitForFunctionAsync("document.getElementById('status').textContent==='Completed' || document.getElementById('status').textContent==='Failed' || document.getElementById('error').textContent.trim().length>0");
        string error = await page.Locator("#error").TextContentAsync() ?? "";
        if (!string.IsNullOrWhiteSpace(error)) throw new Exception($"Dhrystone+JIT failed in {mode}: {error}");
        await Status(page, "Completed");
        await page.WaitForFunctionAsync("/ALL 18 CONTROL VALUES MATCH[\\s\\S]*ALL 4 STRING VALUES MATCH: YES[\\s\\S]*GUEST DMIPS:\\s+\\d+\\.\\d+/.test(document.getElementById('printOutput').textContent)");
        string text = await GuestOutput(page);
        int resultStart = text.LastIndexOf("RUNNING     5000 PASSES", StringComparison.Ordinal);
        string resultText = resultStart >= 0 ? text[resultStart..] : "";
        if (!resultText.Contains("ALL 18 CONTROL VALUES MATCH") || !resultText.Contains("ALL 4 STRING VALUES MATCH: YES")
            || resultText.Contains("DMIPS UNAVAILABLE") || !System.Text.RegularExpressions.Regex.IsMatch(resultText, @"GUEST DMIPS:\s+\d+\.\d+"))
            throw new Exception($"Dhrystone+JIT controls/timer failed in {mode}: {resultText}");
        var statistics = await page.EvaluateAsync<JsonElement>("window.__events.findLast(e=>e.type==='statistics').data");
        long instructions = statistics.GetProperty("completedInstructions").GetInt64();
        if (instructions <= 0) throw new Exception($"Dhrystone+JIT produced no instructions in {mode}");
        var state = await page.EvaluateAsync<JsonElement>("window.__events.findLast(e=>e.type==='machineRegisters').data");
        if (mode is "supervisor-hardware" or "native" && state.GetProperty("executionModel").GetString() != "Hardware")
            throw new Exception($"Dhrystone+JIT mode {mode} did not use the hardware execution owner: {state}");
        samples.Add(new { mode, instructions, statistics });
        Console.WriteLine($"DHRYSTONE JIT {mode}: {statistics.GetProperty("elapsedSeconds").GetDouble():F4}s / {instructions} instructions");
        await File.WriteAllTextAsync(Path.Combine(output, $"dhrystone-jit-{mode}.txt"), text);
        await page.ClickAsync("#reset"); await Status(page, "Idle");
    }
    await File.WriteAllTextAsync(Path.Combine(output, "dhrystone-modes-jit.json"),
        JsonSerializer.Serialize(samples, new JsonSerializerOptions { WriteIndented = true }));
});
await Check("dhrystone-parallel-sessions", async (first, _) =>
{
    first.SetDefaultTimeout(180000);
    await using var secondContext = await browser.NewContextAsync(new() { Locale = "en-US", ViewportSize = new() { Width = 1440, Height = 900 } });
    var second = await Open(secondContext);
    second.SetDefaultTimeout(180000);
    async Task Run(IPage page)
    {
        await page.ClickAsync("#examplesTab");
        await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"web-jobs/dhrystone-max.json\"]')");
        await page.SelectOptionAsync("#exampleSelect", "web-jobs/dhrystone-max.json");
        await page.ClickAsync("#exampleLoad");
        await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='web-jobs/dhrystone-max.json' && !document.getElementById('run').disabled");
        await page.ClickAsync("#run");
        await page.WaitForFunctionAsync("document.getElementById('status').textContent==='Completed'");
        string text = await page.Locator("#printOutput").TextContentAsync() ?? "";
        int start = text.LastIndexOf("RUNNING     5000 PASSES", StringComparison.Ordinal);
        string tail = start >= 0 ? text[start..] : text[^Math.Min(text.Length, 400)..];
        if (!tail.Contains("ALL 18 CONTROL VALUES MATCH") || !tail.Contains("ALL 4 STRING VALUES MATCH: YES") || !tail.Contains("GUEST DMIPS:"))
            throw new Exception("Parallel Dhrystone controls failed: " + tail);
    }
    string firstId = await first.EvaluateAsync<string>("window.__sessionId");
    string secondId = await second.EvaluateAsync<string>("window.__sessionId");
    if (firstId == secondId) throw new Exception("Parallel sessions share a session id");
    await Task.WhenAll(Run(first), Run(second));
});
await Check("json-preset-upload", async (page, _) =>
{
    await SelectProfile(page, "supervisor-hardware");
    await Upload(page,File.ReadAllText("examples/web-jobs/dhrystone-max.json"),"dhrystone-max.json");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='dubna' && document.getElementById('statistics').checked");
    if(await page.Locator("#autoRefresh").IsCheckedAsync() || await page.Locator("#decodeMemory").IsCheckedAsync()) throw new Exception("File preset did not disable inspection");
    await page.ClickAsync("#editorTab"); await page.FillAsync("#sourceText",File.ReadAllText("examples/web-jobs/dhrystone-virtual.json"));
    await page.ClickAsync("#sourceLoad");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='editor.json' && document.getElementById('speed').value==='virtual'");
    string session=await page.EvaluateAsync<string>("window.__sessionId");
    byte[] actual=await File.ReadAllBytesAsync(Path.Combine(RepositoryPaths.WebSessionsDirectory,session,"job.dub"));
    if(!actual.SequenceEqual(await File.ReadAllBytesAsync("examples/dhrystone-forex.dub"))) throw new Exception("JSON preset changed the benchmark source");
    if(await page.Locator("#status").TextContentAsync()!="Idle") throw new Exception("Loading a preset started execution");
});
await Check("json-machine-examples", async (page, _) =>
{
    foreach(string model in new[]{"functional","hardware"}) {
        await SelectProfile(page, "supervisor-" + model);
        await page.ClickAsync("#examplesTab"); await page.WaitForFunctionAsync("document.getElementById('exampleSelect').options.length>1");
        await page.SelectOptionAsync("#exampleSelect","machines/supervisor-"+model+".json"); await page.ClickAsync("#exampleLoad");
        await page.WaitForFunctionAsync("name=>document.getElementById('fileName').textContent===name","machines/supervisor-"+model+".json");
        if(await page.Locator("#machineModel").InputValueAsync()!="supervisor-"+model) throw new Exception("Machine JSON did not select its execution model");
        await page.CheckAsync("input[value=full]"); await page.ClickAsync("#run"); await Status(page,"Completed");
        if(!string.IsNullOrEmpty(await page.Locator("#error").TextContentAsync())) throw new Exception("Ready machine JSON failed");
        await page.ClickAsync("#reset"); await Status(page,"Idle");
    }
});
await Check("supervisor-hardware-dub-selection", async (page, _) =>
{
    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"fortran.dub\"]')");
    await page.SelectOptionAsync("#exampleSelect", "fortran.dub");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='fortran.dub' && !document.getElementById('run').disabled");
    await SelectProfile(page, "supervisor-hardware");
    if (await page.Locator("#fileName").InnerTextAsync() != "fortran.dub") throw new Exception("Changing model replaced the selected .dub");
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-hardware") throw new Exception("Selecting .dub silently changed the model");
    await SelectProfile(page, "supervisor-functional");
    await page.ClickAsync("#run"); await Status(page, "Completed");
    if (!(await GuestOutput(page)).Contains("HELLO, WORLD!", StringComparison.OrdinalIgnoreCase)) throw new Exception("The same selected .dub did not run in Supervisor functional");
});
await Check("supervisor-hosted-simple", async (page, _) =>
{
    if (!await page.Locator("input[value=full]").IsCheckedAsync()) throw new Exception("Full run is not the default");
    await SelectProfile(page, "supervisor-functional");
    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"fortran.dub\"]')");
    await page.SelectOptionAsync("#exampleSelect", "fortran.dub");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='fortran.dub' && !document.getElementById('run').disabled");
    await page.ClickAsync("#exampleRun"); await Status(page, "Completed");
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-functional") throw new Exception("Selected supervisor fell back to Dubna");
    if (!(await GuestOutput(page)).Contains("HELLO, WORLD!", StringComparison.OrdinalIgnoreCase)) throw new Exception("Hosted supervisor Fortran failed");
    await page.WaitForFunctionAsync("window.__events.some(e=>e.type==='machineRegisters' && e.data.processorProfile==='Supervisor' && e.data.serviceRuntime==='HostedDubna' && e.data.memoryModel==='Mapped')");
    if (!(await page.Locator("#machineStateInfo").InnerTextAsync()).Contains("Hosted Dubna services")) throw new Exception("Hosted services are not disclosed");
    await page.ClickAsync("#editorTab");
    await page.FillAsync("#sourceText", File.ReadAllText("examples/fortran.dub").Replace("Hello, World!", "SUPERVISOR EDITOR OK"));
    await page.ClickAsync("#sourceRun"); await Status(page, "Completed");
    await page.WaitForFunctionAsync("document.getElementById('printOutput').textContent.includes('SUPERVISOR EDITOR OK')");
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-functional") throw new Exception("Editor changed the supervisor profile");
});
await Check("supervisor-hosted-debug", async (page, _) =>
{
    await Upload(page);
    await SelectProfile(page, "supervisor-functional");
    if (await page.Locator("#fileName").InnerTextAsync() != "smoke.dub") throw new Exception("Selecting supervisor replaced the existing job with a JSON template");
    await page.CheckAsync("input[value=debug]"); await page.ClickAsync("#run"); await Status(page, "Paused");
    await page.ClickAsync("#step");
    await page.WaitForFunctionAsync("document.getElementById('instructionCount').textContent==='1 instruction'");
    await page.ClickAsync("#resume"); await Status(page, "Completed");
});
await Check("examples-browser", async (page, _) =>
{
    await SelectProfile(page, "supervisor-functional");
    await page.ClickAsync("#examplesTab"); await page.Locator("#examplesPane.show").WaitForAsync();
    await page.WaitForFunctionAsync("document.getElementById('exampleSelect').options.length>100");
    await page.FillAsync("#exampleFilter","fortran");
    await page.SelectOptionAsync("#exampleSelect","fortran.dub");
    await page.WaitForFunctionAsync("document.getElementById('exampleSource').textContent.includes('Hello, World!')");
    await page.ClickAsync("#exampleLoad");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='fortran.dub'");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='supervisor-functional'");
    if (await page.Locator("#status").TextContentAsync()!="Idle") throw new Exception("Loading an example executed it");
    await SelectProfile(page, "supervisor-functional");
    await page.CheckAsync("input[value=full]"); await page.ClickAsync("#exampleRun"); await Status(page,"Completed");
    if (!(await GuestOutput(page)).Contains("HELLO, WORLD!",StringComparison.OrdinalIgnoreCase)) throw new Exception("Selected example did not run");
    string id=await page.EvaluateAsync<string>("window.__sessionId");
    byte[] saved=await File.ReadAllBytesAsync(Path.Combine(RepositoryPaths.WebSessionsDirectory,id,"job.dub"));
    if (!saved.SequenceEqual(await File.ReadAllBytesAsync("examples/fortran.dub"))) throw new Exception("Example contents changed during load");
    await page.ScreenshotAsync(new() {Path=Path.Combine(output,"examples-browser.png"),FullPage=true,Animations=ScreenshotAnimations.Disabled});
    await page.ClickAsync("#reset"); await Status(page,"Idle");
    await page.FillAsync("#exampleFilter","grafor/watanabe"); await page.SelectOptionAsync("#exampleSelect","grafor/watanabe.dub");
    await page.WaitForFunctionAsync("document.getElementById('exampleSource').textContent.includes('call symbol')");
    await page.CheckAsync("input[value=debug]"); await page.ClickAsync("#exampleRun"); await Status(page,"Paused");
    if (await page.Locator("#exampleLoad").IsEnabledAsync() || await page.Locator("#exampleRun").IsEnabledAsync()) throw new Exception("Examples can replace an active job");
    await page.FillAsync("#exampleFilter","hello");
    if (await page.Locator("#status").TextContentAsync()!="Paused") throw new Exception("Browsing examples changed machine state");
    var invalid=await page.APIRequest.GetAsync(root+"/api/examples/source?id="+Uri.EscapeDataString("../besm6.json"));
    if (invalid.Status!=404) throw new Exception("Example endpoint accepts a path outside the catalog");
});
await Check("profiles-modes-and-example-dub", async (page, _) =>
{
    await SelectProfile(page, "supervisor-functional");
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-functional") throw new Exception("Supervisor functional mode was not selected");
    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"fortran.dub\"]')");
    await page.SelectOptionAsync("#exampleSelect", "fortran.dub");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='fortran.dub'");
    int completed = await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='completed').length");
    await page.ClickAsync("#exampleRun");
    await page.WaitForFunctionAsync("n=>window.__events.filter(e=>e.type==='completed').length>n", completed);
    await Status(page, "Completed");
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-functional") throw new Exception("Example changed Supervisor functional mode");
    if (!(await GuestOutput(page)).Contains("HELLO, WORLD!", StringComparison.OrdinalIgnoreCase)) throw new Exception("Supervisor functional example did not run");

    await SelectProfile(page, "supervisor-hardware");
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-hardware") throw new Exception("Supervisor hardware mode was not selected");

    await SelectProfile(page, "os-dubna-card");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='os-dubna-card' && !document.getElementById('launchPlanSummary').textContent.includes('Не удалось')");
    if (await page.Locator("#run").IsEnabledAsync()) await page.WaitForFunctionAsync("document.getElementById('launchPlanSummary').textContent.length>0");
    await page.SelectOptionAsync("#exampleSelect", "decks/hello.dub");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='decks/hello.dub' && document.getElementById('machineModel').value==='os-dubna-card'");
    string id = await page.EvaluateAsync<string>("window.__sessionId");
    string session = Path.Combine(RepositoryPaths.WebSessionsDirectory, id);
    using (var merged = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(session, "job.dub"))))
    {
        if (merged.RootElement.GetProperty("nativeOs").GetString() != "dubna") throw new Exception("Native OS .dub did not merge into a Dubna machine config");
        var card = merged.RootElement.GetProperty("devices").GetProperty("media").EnumerateArray()
            .Single(entry => entry.GetProperty("kind").GetString() == "card");
        string staged = card.GetProperty("file").GetString()!;
        if (!File.Exists(Path.Combine(session, staged))) throw new Exception("Native OS card deck was not staged");
        if (!(await File.ReadAllTextAsync(Path.Combine(session, staged))).Contains("*NAME HELLO", StringComparison.Ordinal)) throw new Exception("Native OS card deck content differs");
    }
    if (!string.IsNullOrWhiteSpace(await page.Locator("#error").TextContentAsync())) throw new Exception("Native OS .dub example load reported an error");

    await page.ReloadAsync();
    await page.WaitForFunctionAsync("document.getElementById('connection').dataset.state === 'Connected'");
    await SelectProfile(page, "dispak");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='dispak'");
    if (!string.IsNullOrWhiteSpace(await page.Locator("#error").TextContentAsync())) throw new Exception("DISPAK profile load reported an error");
    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"decks/hello.dub\"]')");
    await page.SelectOptionAsync("#exampleSelect", "decks/hello.dub");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='decks/hello.dub' && document.getElementById('machineModel').value==='dispak'");
    string dispakSession = Path.Combine(RepositoryPaths.WebSessionsDirectory, await page.EvaluateAsync<string>("window.__sessionId"));
    using (var merged = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dispakSession, "job.dub"))))
    {
        var tape = merged.RootElement.GetProperty("devices").GetProperty("paperTapes").EnumerateArray()
            .Single(entry => entry.GetProperty("reader").GetInt32() == 0);
        string stagedTape = tape.GetProperty("file").GetString()!;
        if (!File.Exists(Path.Combine(dispakSession, stagedTape))) throw new Exception("DISPAK job tape was not staged");
        if (!(await File.ReadAllTextAsync(Path.Combine(dispakSession, stagedTape))).Contains("*NAME HELLO", StringComparison.Ordinal))
            throw new Exception("DISPAK job tape content differs");
    }
    if (!string.IsNullOrWhiteSpace(await page.Locator("#error").TextContentAsync())) throw new Exception("DISPAK .dub example load reported an error");
});

await Check("web-scenarios-and-queue", async (page, _) =>
{
    await page.WaitForFunctionAsync("document.getElementById('launchPlanSummary').textContent.includes('Programs of Dubna')");
    if (!await page.Locator("#advancedConfigPanel").IsHiddenAsync()) throw new Exception("Advanced profile selector is visible for the default scenario");
    if (await page.Locator("#keepOsReady").IsEnabledAsync()) throw new Exception("Keep OS ready must be unavailable for hosted programs");
    await SelectScenario(page, "os-dubna");
    await page.WaitForFunctionAsync("document.getElementById('launchPlanSummary').textContent.includes('OS Dubna') && document.getElementById('launchPlanSummary').textContent.includes('Native OS session')");
    await page.WaitForFunctionAsync("document.getElementById('launchReasons').textContent.includes('Debug') && document.getElementById('launchReasons').textContent.includes('not available')");
    if (await page.Locator("input[value=debug]").IsEnabledAsync()) throw new Exception("Debug must be disabled for a native guest OS");
    if (!await page.Locator("#keepOsReady").IsEnabledAsync()) throw new Exception("Keep OS ready is not explicit for an OS scenario");
    if (await page.Locator("#run").IsEnabledAsync() == false) throw new Exception("OS scenario cannot start without an uploaded file");
    if (!await page.Locator("#exampleSelect").InputValueAsync().ContinueWith(t => t.Result == "")) throw new Exception("Changing scenario loaded an example");

    string deck = File.ReadAllText("examples/decks/hello.dub");
    await page.WaitForFunctionAsync("!document.getElementById('queueAdd').disabled");
    await page.Locator("#queueFile").SetInputFilesAsync(new[]
    {
        new FilePayload { Name = "scenario-one.dub", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(deck) },
        new FilePayload { Name = "scenario-two.dub", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(deck) },
    });
    await page.WaitForFunctionAsync("document.querySelectorAll('#jobQueueList li').length===2 && document.getElementById('jobQueueList').textContent.includes('scenario-two.dub')");
    await page.ClickAsync("#queuePause");
    await page.WaitForFunctionAsync("document.getElementById('queueStatus').textContent.includes('Paused')");
    await page.ClickAsync("#queueResume");
    await page.WaitForFunctionAsync("document.getElementById('queueStatus').textContent.includes('Running')");
    await page.Locator("#jobQueueList .queue-remove").First.ClickAsync();
    await page.WaitForFunctionAsync("document.querySelectorAll('#jobQueueList li').length===1 && document.getElementById('jobQueueList').textContent.includes('scenario-two.dub')");

    // Changing the scenario/profile does not load an example or reset the session queue.
    await SelectScenario(page, "hosted");
    await page.WaitForFunctionAsync("document.getElementById('jobQueuePanel').hidden && document.getElementById('launchPlanSummary').textContent.includes('Programs of Dubna')");
    await SelectScenario(page, "os-dubna");
    await page.WaitForFunctionAsync("!document.getElementById('jobQueuePanel').hidden && document.querySelectorAll('#jobQueueList li').length===1 && document.getElementById('jobQueueList').textContent.includes('scenario-two.dub')");
    if (await page.Locator("#status").TextContentAsync() != "Idle") throw new Exception("Scenario switching changed machine state");
    if ((await page.Locator("#fileName").TextContentAsync() ?? "") != "No file selected") throw new Exception("Scenario switching replaced the selected file");
});

await Check("web-peripherals-by-profile", async (page, _) =>
{
    await Upload(page, tiny); await page.CheckAsync("input[value=full]");
    await page.ClickAsync("#run"); await Status(page, "Completed");
    await page.WaitForFunctionAsync("document.getElementById('paperTapeTab').closest('li').hidden && document.getElementById('cardReaderTab').closest('li').hidden");
    foreach (string tab in new[] { "printTab", "punchTab", "plotterTab", "terminalTab", "storageTab" })
        if (await page.Locator("#" + tab).IsVisibleAsync() == false) throw new Exception("Hosted profile hid " + tab);

    var config = JsonSerializer.Deserialize<Besm6.Runtime.Loading.MachineJobConfiguration>(
        File.ReadAllText("examples/machines/supervisor-functional.json"),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    config.MemoryWords = new()
    {
        new() { Address = 8, Raw50 = Besm6.Architecture.Memory.MemoryWord50.Form(new(Asm("stop, stop")), false, false).RawValue }
    };
    config.InstructionLimit = 20;
    config.Devices = new Besm6.Runtime.Loading.MachineDeviceConfiguration
    {
        Printers = new() { 0 }, EsPrinters = new() { 1 }, CardPunches = new() { 0 },
        PaperTapePunches = new() { 1 }, Plotter = true, Consoles = new() { 0 },
        SerialTerminals = new() { 1, 2 }, ScratchDrums = new() { 0 },
        ScratchDisks = new() { new() { Unit = 2, Volume = 2052 } }
    };
    string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    await Upload(page, json, "peripherals.json");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='supervisor-functional'");
    await page.ClickAsync("#run"); await Status(page, "Completed");
    await page.WaitForFunctionAsync("""
    (() => {
      const visible = id => !document.getElementById(id).closest('li').hidden;
      return !document.getElementById('printerSection').hidden && !document.getElementById('esPrinterSection').hidden
        && visible('paperTapeTab') && visible('plotterTab') && visible('terminalTab') && visible('storageTab')
        && document.getElementById('cardReaderTab').closest('li').hidden
        && !document.getElementById('plotterClcSection').hidden && document.getElementById('plotterCanvasSection').hidden
        && document.getElementById('storageMounts').textContent.includes('Drum')
        && document.getElementById('storageMounts').textContent.includes('Disk');
    })()
    """);
    var state = await page.EvaluateAsync<JsonElement>("""
    (() => ({
      printer: [...document.getElementById('printerUnit').options].map(o => o.value),
      es: [...document.getElementById('esPrinterUnit').options].map(o => o.value),
      paperPunch: [...document.getElementById('paperPunchUnit').options].map(o => o.value),
      lines: [...document.getElementById('terminalLine').options].map(o => o.value),
      targets: [...document.getElementById('terminalTarget').options].map(o => o.value),
      help: document.getElementById('mediaHelp').textContent,
      mountDisabled: document.getElementById('mediaMount').disabled
    }))()
    """);
    if (!state.GetProperty("printer").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "0" })
        || !state.GetProperty("es").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "1" })
        || !state.GetProperty("paperPunch").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "1" })
        || !state.GetProperty("lines").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "terminal", "serial:2" })
        || !state.GetProperty("targets").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "console:0", "serial:1", "serial:2" })
        || !state.GetProperty("help").GetString()!.Contains("machine.json")
        || !state.GetProperty("mountDisabled").GetBoolean())
        throw new Exception("Standalone profile devices were not applied: " + state);
    await page.ClickAsync("#storageTab");
    await page.WaitForFunctionAsync("document.querySelector('#mediaSource option[value=\"mounted:Disk:2\"]')");
    await page.SelectOptionAsync("#mediaSource", "mounted:Disk:2");
    await page.ClickAsync("#mediaRead");
    await page.WaitForFunctionAsync("document.getElementById('mediaDisassembly').textContent.length > 0");
    await page.ClickAsync("#terminalTab"); await page.Locator("#terminalPane.show").WaitForAsync();
    await page.ClickAsync("#paperTapeTab"); await page.Locator("#paperTapePane.show").WaitForAsync();
    await page.ClickAsync("#plotterTab"); await page.Locator("#plotterPane.show").WaitForAsync();
    await page.ScreenshotAsync(new() { Path = Path.Combine(output, "web-peripherals-by-profile.png"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
});

await Check("os-profiles-live", async (page, _) =>
{
    if (Environment.GetEnvironmentVariable("BESM6_TEST_OS_PROFILES") != "1") return;
    page.SetDefaultTimeout(180000);
    async Task<int> CompletedCount() => await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='completed').length");
    await SelectScenario(page, "os-dubna");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='os-dubna' && document.getElementById('launchPlanSummary').textContent.length>0 && !document.getElementById('run').disabled");
    int completed = await CompletedCount();
    await page.ClickAsync("#run");
    await page.WaitForFunctionAsync("n=>window.__events.filter(e=>e.type==='completed').length>n", completed);
    await Status(page, "Completed");
    if (!(await page.Locator("#terminalOutput").TextContentAsync() ?? "").Contains("ПЛАНИРОВЩИК")) throw new Exception("OS Dubna profile did not reach planner");

    await page.ReloadAsync();
    await page.WaitForFunctionAsync("document.getElementById('connection').dataset.state === 'Connected'");
    await SelectProfile(page, "os-dubna-card");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='os-dubna-card'");
    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"decks/hello.dub\"]')");
    await page.SelectOptionAsync("#exampleSelect", "decks/hello.dub");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='decks/hello.dub' && document.getElementById('machineModel').value==='os-dubna-card'");
    completed = await CompletedCount();
    await page.ClickAsync("#exampleRun");
    await page.WaitForFunctionAsync("n=>window.__events.filter(e=>e.type==='completed').length>n", completed);
    await Status(page, "Completed");
    if (!(await GuestOutput(page)).Contains("HELLO", StringComparison.OrdinalIgnoreCase)) throw new Exception("OS Dubna card-job profile produced no hello listing");

    await page.ReloadAsync();
    await page.WaitForFunctionAsync("document.getElementById('connection').dataset.state === 'Connected'");
    await SelectProfile(page, "dispak");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='dispak' && document.getElementById('launchPlanSummary').textContent.length>0 && !document.getElementById('run').disabled");
    completed = await CompletedCount();
    await page.ClickAsync("#run");
    await page.WaitForFunctionAsync("n=>window.__events.filter(e=>e.type==='completed').length>n", completed);
    await Status(page, "Completed");
    if (!(await page.Locator("#terminalOutput").TextContentAsync() ?? "").Contains("CM1")) throw new Exception("DISPAK profile did not reach ready marker");

    await page.ReloadAsync();
    await page.WaitForFunctionAsync("document.getElementById('connection').dataset.state === 'Connected'");
    await SelectProfile(page, "dispak");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='dispak'");
    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"decks/hello.dub\"]')");
    await page.SelectOptionAsync("#exampleSelect", "decks/hello.dub");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='decks/hello.dub' && document.getElementById('machineModel').value==='dispak'");
    string dispakSession = Path.Combine(RepositoryPaths.WebSessionsDirectory, await page.EvaluateAsync<string>("window.__sessionId"));
    using (var merged = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dispakSession, "job.dub"))))
    {
        var tape = merged.RootElement.GetProperty("devices").GetProperty("paperTapes").EnumerateArray()
            .Single(entry => entry.GetProperty("reader").GetInt32() == 0);
        string stagedTape = tape.GetProperty("file").GetString()!;
        if (!File.Exists(Path.Combine(dispakSession, stagedTape))) throw new Exception("DISPAK job tape was not staged");
        if (!(await File.ReadAllTextAsync(Path.Combine(dispakSession, stagedTape))).Contains("*NAME HELLO", StringComparison.Ordinal))
            throw new Exception("DISPAK job tape content differs");
    }
    completed = await CompletedCount();
    await page.ClickAsync("#exampleRun");
    await page.WaitForFunctionAsync("n=>window.__events.filter(e=>e.type==='completed').length>n", completed);
    await Status(page, "Completed");
    if (!(await GuestOutput(page)).Contains("HELLO FROM OS DUBNA", StringComparison.OrdinalIgnoreCase))
        throw new Exception("DISPAK tape job profile produced no hello listing");

    string uploadDeck = "*NAME UPLOAD\n*FORTRAN\n        PRINT 1000\n        STOP\n 1000   FORMAT(' DISPAK UPLOAD OK')\n        END\n*EXECUTE\n*END FILE\n";
    await page.Locator("#file").SetInputFilesAsync(new FilePayload
    {
        Name = "dispak-upload.dub", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(uploadDeck)
    });
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='dispak-upload.dub' && document.getElementById('machineModel').value==='dispak'");
    completed = await CompletedCount();
    await page.ClickAsync("#run");
    await page.WaitForFunctionAsync("n=>window.__events.filter(e=>e.type==='completed').length>n", completed);
    await Status(page, "Completed");
    if (!(await GuestOutput(page)).Contains("DISPAK UPLOAD OK", StringComparison.OrdinalIgnoreCase))
        throw new Exception("Uploaded DISPAK .dub job produced no listing");
});

await Check("os-job-queue", async (page, _) =>
{
    if (Environment.GetEnvironmentVariable("BESM6_TEST_OS_PROFILES") != "1") return;
    page.SetDefaultTimeout(180000);
    string deck = File.ReadAllText("examples/decks/hello.dub");
    await SelectScenario(page, "os-dubna");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='os-dubna' && document.getElementById('launchPlanSummary').textContent.length>0 && !document.getElementById('run').disabled");
    await page.WaitForFunctionAsync("!document.getElementById('queueAdd').disabled");
    await page.Locator("#queueFile").SetInputFilesAsync(new[]
    {
        new FilePayload { Name = "queue-one.dub", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(deck) },
        new FilePayload { Name = "queue-two.dub", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(deck) },
    });
    await page.WaitForFunctionAsync("document.querySelectorAll('#jobQueueList li').length===2");
    if (!(await page.Locator("#jobQueueList").TextContentAsync() ?? "").Contains("queue-two.dub"))
        throw new Exception("Queued task name was not displayed");
    if (!(await page.Locator("#queueStatus").TextContentAsync() ?? "").Contains("выполняется") &&
        !(await page.Locator("#queueStatus").TextContentAsync() ?? "").Contains("Running"))
        throw new Exception("Queue state was not displayed");
    string sessionId = await page.EvaluateAsync<string>("window.__sessionId");
    string sessionDirectory = Path.Combine(RepositoryPaths.WebSessionsDirectory, sessionId);
    if (Directory.GetFiles(sessionDirectory, "media-*.bin").Length < 2)
        throw new Exception("Pre-start tasks were not staged into the session directory");
    await page.ClickAsync("#run");
    await Status(page, "Completed");
    if (!string.IsNullOrWhiteSpace(await page.Locator("#error").TextContentAsync()))
        throw new Exception("Queued native OS tasks failed");
    string output = await GuestOutput(page);
    int hellos = System.Text.RegularExpressions.Regex.Matches(output, "HELLO FROM OS DUBNA").Count;
    if (hellos < 2) throw new Exception($"Queued native OS tasks produced {hellos} hello listings: {output}");
    if ((await page.Locator("#terminalOutput").TextContentAsync() ?? "").Split("ПЛАНИРОВЩИК").Length != 2)
        throw new Exception("Native OS queued tasks did not stay on one booted machine");
    await page.ClickAsync("#reset"); await Status(page, "Idle");
});

await Check("os-live-queue-while-running", async (page, _) =>
{
    if (Environment.GetEnvironmentVariable("BESM6_TEST_OS_PROFILES") != "1") return;
    page.SetDefaultTimeout(180000);
    string deck = File.ReadAllText("examples/decks/hello.dub");
    await SelectScenario(page, "os-dubna");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='os-dubna' && document.getElementById('launchPlanSummary').textContent.length>0 && !document.getElementById('run').disabled");
    await page.WaitForFunctionAsync("!document.getElementById('queueAdd').disabled");
    await page.Locator("#queueFile").SetInputFilesAsync(new FilePayload
    {
        Name = "live-first.dub", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(deck)
    });
    await page.WaitForFunctionAsync("document.getElementById('jobQueueList').textContent.includes('live-first.dub')");
    await page.ClickAsync("#run");
    await Status(page, "Running");
    await page.Locator("#queueFile").SetInputFilesAsync(new FilePayload
    {
        Name = "live-while-busy.dub", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(deck)
    });
    await page.WaitForFunctionAsync("document.getElementById('jobQueueList').textContent.includes('live-while-busy.dub')");
    await Status(page, "Completed");
    if (!string.IsNullOrWhiteSpace(await page.Locator("#error").TextContentAsync()))
        throw new Exception("Live queue submission failed: " + await page.Locator("#error").TextContentAsync());
    string output = await GuestOutput(page);
    int hellos = System.Text.RegularExpressions.Regex.Matches(output, "HELLO FROM OS DUBNA").Count;
    if (hellos < 2) throw new Exception($"Live queue produced {hellos} hello listings: {output}");
    string terminal = await page.Locator("#terminalOutput").TextContentAsync() ?? "";
    if (System.Text.RegularExpressions.Regex.Matches(terminal, "ПЛАНИРОВЩИК").Count != 1 ||
        System.Text.RegularExpressions.Regex.Matches(terminal, "W23").Count != 1)
        throw new Exception("Live queue submission rebooted the loaded OS");
    await page.ClickAsync("#reset"); await Status(page, "Idle");
});

await Check("os-dispak-queue", async (page, _) =>
{
    if (Environment.GetEnvironmentVariable("BESM6_TEST_OS_PROFILES") != "1") return;
    page.SetDefaultTimeout(180000);
    string deck = File.ReadAllText("examples/decks/hello.dub");
    await SelectScenario(page, "os-dispak");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='dispak' && document.getElementById('launchPlanSummary').textContent.length>0 && !document.getElementById('run').disabled");
    await page.WaitForFunctionAsync("!document.getElementById('queueAdd').disabled");
    await page.Locator("#queueFile").SetInputFilesAsync(new[]
    {
        new FilePayload { Name = "dispak-one.dub", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(deck) },
        new FilePayload { Name = "dispak-two.dub", MimeType = "text/plain", Buffer = Encoding.UTF8.GetBytes(deck) },
    });
    await page.WaitForFunctionAsync("document.querySelectorAll('#jobQueueList li').length===2 && document.getElementById('jobQueueList').textContent.includes('dispak-two.dub')");
    await page.ClickAsync("#run");
    await Status(page, "Completed");
    if (!string.IsNullOrWhiteSpace(await page.Locator("#error").TextContentAsync()))
        throw new Exception("Queued DISPAK tasks failed: " + await page.Locator("#error").TextContentAsync());
    string output = await GuestOutput(page);
    int hellos = System.Text.RegularExpressions.Regex.Matches(output, "HELLO FROM OS DUBNA").Count;
    if (hellos < 2) throw new Exception($"Queued DISPAK tasks produced {hellos} hello listings: {output}");
    await page.ClickAsync("#reset"); await Status(page, "Idle");
});

await Check("os-live-example", async (page, _) =>
{
    if (Environment.GetEnvironmentVariable("BESM6_TEST_OS_PROFILES") != "1") return;
    page.SetDefaultTimeout(180000);
    async Task<int> CompletedCount() => await page.EvaluateAsync<int>("window.__events.filter(e=>e.type==='completed').length");
    await SelectScenario(page, "os-dubna");
    await page.WaitForFunctionAsync("document.getElementById('machineModel').value==='os-dubna' && document.getElementById('launchPlanSummary').textContent.length>0 && !document.getElementById('run').disabled");
    await page.CheckAsync("#keepOsReady");
    await page.WaitForFunctionAsync("document.getElementById('launchPlanSummary').textContent.includes('оставить ОС загруженной') || document.getElementById('launchPlanSummary').textContent.includes('keep OS ready')");
    int completed = await CompletedCount();
    await page.ClickAsync("#run");
    await page.WaitForFunctionAsync("n=>window.__events.filter(e=>e.type==='completed').length>n", completed);
    await Status(page, "Completed");
    string terminal = await page.Locator("#terminalOutput").TextContentAsync() ?? "";
    if (!terminal.Contains("ПЛАНИРОВЩИК")) throw new Exception("OS Dubna live profile did not reach planner");

    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"decks/hello.dub\"]')");
    await page.SelectOptionAsync("#exampleSelect", "decks/hello.dub");
    await page.WaitForFunctionAsync("document.getElementById('exampleSource').textContent.includes('*NAME HELLO')");

    for (int attempt = 1; attempt <= 2; attempt++)
    {
        completed = await CompletedCount();
        await page.ClickAsync("#exampleRun");
        await page.WaitForFunctionAsync("n=>window.__events.filter(e=>e.type==='completed').length>n", completed);
        await Status(page, "Completed");
        if (!string.IsNullOrWhiteSpace(await page.Locator("#error").TextContentAsync()))
            throw new Exception("Live example submission reported an error");
        string output = await GuestOutput(page);
        int hellos = System.Text.RegularExpressions.Regex.Matches(output, "HELLO FROM OS DUBNA").Count;
        if (hellos < attempt * 2)
            throw new Exception($"Live example submission {attempt} produced {hellos} hello listings: {output}");
        terminal = await page.Locator("#terminalOutput").TextContentAsync() ?? "";
        if (System.Text.RegularExpressions.Regex.Matches(terminal, "ПЛАНИРОВЩИК").Count != 1 ||
            System.Text.RegularExpressions.Regex.Matches(terminal, "W23").Count != 1)
            throw new Exception("Live example submission rebooted the loaded OS");
    }
    await page.ClickAsync("#reset"); await Status(page, "Idle");
});

await Check("source-editor", async (page, _) =>
{
    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.getElementById('exampleSelect').options.length>100");
    await page.SelectOptionAsync("#exampleSelect", "fortran.dub");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSource .syntax-keyword') && !document.getElementById('exampleEdit').disabled");
    string original = await page.Locator("#exampleSource").TextContentAsync() ?? "";
    if (original != await File.ReadAllTextAsync("examples/fortran.dub")) throw new Exception("Highlighting changed source text");
    await page.ClickAsync("#exampleEdit"); await page.Locator("#editorPane.show").WaitForAsync();
    string normalized = original.Replace("\r\n", "\n");
    if (await page.Locator("#sourceText").InputValueAsync() != normalized) throw new Exception("Edit copy changed source");
    string edited = normalized.Replace("Hello, World!", "EDITOR OK");
    await page.FillAsync("#sourceText", edited); await page.CheckAsync("input[value=full]"); await page.ClickAsync("#sourceRun"); await Status(page, "Completed");
    await page.WaitForFunctionAsync("document.getElementById('printOutput').textContent.includes('EDITOR OK')");
    string session = await page.EvaluateAsync<string>("window.__sessionId");
    if (await File.ReadAllTextAsync(Path.Combine(RepositoryPaths.WebSessionsDirectory,session,"job.dub")) != edited) throw new Exception("Editor text did not reach the machine");
    await page.ScreenshotAsync(new() { Path=Path.Combine(output,"source-editor.png"),FullPage=true });
    string hostile = "*fortran\n      print *, '<img src=x onerror=window.__sourceXss=1>'\n*end file\n";
    await page.FillAsync("#sourceText", hostile);
    if (await page.Locator("#sourcePreview").TextContentAsync() != hostile || await page.Locator("#sourcePreview img").CountAsync() != 0
        || await page.EvaluateAsync<bool>("!!window.__sourceXss")) throw new Exception("Source text became HTML");
    await page.FillAsync("#sourceText", loop); await page.FillAsync("#instructionLimit","1000000000"); await page.ClickAsync("#sourceRun"); await Status(page,"Running");
    await page.FillAsync("#sourceText", tiny);
    if (await page.Locator("#sourceRun").IsEnabledAsync() || await page.Locator("#status").TextContentAsync() != "Running") throw new Exception("Editing replaced an active job");
    await page.ClickAsync("#stop"); await Status(page,"Halted");
});
await Check("terminal-input", async (page, _) =>
{
    string job = Raw([Asm("*71 1003"),Asm("*71 1004"),Asm("stop"),(6UL<<39)|(517UL<<24)|517UL,(4UL<<39)|(517UL<<24)|517UL,0UL]);
    await Upload(page, job); await page.CheckAsync("input[value=full]");
    foreach (string target in new[] { "terminal", "teletype" })
    {
        await page.ClickAsync("#run"); await Status(page,"WaitingInput");
        await page.Locator("#terminalPane.show").WaitForAsync();
        if (await page.Locator("#run").IsEnabledAsync() || await page.Locator("#stop").IsDisabledAsync()) throw new Exception("Invalid controls while waiting for input");
        await page.SelectOptionAsync("#terminalTarget", target); await page.FillAsync("#terminalInput","AB"); await page.ClickAsync("#terminalSend");
        await Status(page,"Completed"); await page.WaitForFunctionAsync("document.getElementById('terminalOutput').textContent.includes('AB')");
        await page.ClickAsync("#reset"); await Status(page,"Idle");
    }
    await page.ClickAsync("#run"); await Status(page,"WaitingInput"); await page.ClickAsync("#reset"); await Status(page,"Idle");
    await page.SelectOptionAsync("#terminalTarget","terminal"); await page.FillAsync("#terminalInput","PREQUEUED"); await page.ClickAsync("#terminalSend");
    await page.WaitForFunctionAsync("window.__events.some(e=>e.type==='inputAccepted')");
    await page.ClickAsync("#run"); await Status(page,"Completed");
    if (!(await page.Locator("#terminalOutput").TextContentAsync())!.Contains("PREQUE")) throw new Exception("Prequeued input was lost");
    await page.ScreenshotAsync(new() { Path=Path.Combine(output,"terminal-input.png"),FullPage=true });
});
await Check("punch-formats", async (page, _) =>
{
    await Upload(page, await File.ReadAllTextAsync("examples/libpunch.dub")); await page.CheckAsync("input[value=full]");
    await page.ClickAsync("#run"); await Status(page,"Completed"); await page.ClickAsync("#punchTab");
    await page.WaitForFunctionAsync("document.getElementById('punchCount').textContent==='9 cards'");
    string braille = await page.Locator("#punchOutput").TextContentAsync() ?? "";
    foreach (string format in new[] { "ascii", "grid", "card", "braille" })
    {
        await page.SelectOptionAsync("#punchFormat",format);
        if (format == "card")
        {
            if (await page.Locator("#punchVisual svg").CountAsync() != 9 || await page.Locator("#punchVisual [data-holes] rect").CountAsync() == 0) throw new Exception("Physical cards are missing");
            await page.ScreenshotAsync(new() {Path=Path.Combine(output,"punch-formats.png"),FullPage=true});
        }
        else if (format == "braille") { if (await page.Locator("#punchOutput").TextContentAsync() != braille) throw new Exception("Switching formats changed Braille output"); }
        else
        {
            string text = await page.Locator("#punchOutput").TextContentAsync() ?? "";
            if (!text.Contains(format == "ascii" ? 'O' : '□') || (format == "ascii" && text.Any(c=>c>127))) throw new Exception("Wrong punch text format");
        }
    }
});
await Check("media-mount-and-disassembly", async (page, context) =>
{
    await page.ClickAsync("#storageTab"); await page.Locator("#storagePane.show").WaitForAsync();
    await page.WaitForFunctionAsync("document.querySelector('#mediaSource option[value=\"builtin:monsys.9\"]')");
    byte[] image = new byte[6144]; ulong word=Asm("xta 1002, stop");
    for (int i=0;i<6;i++) image[i]=(byte)(word>>(40-i*8));
    await page.Locator("#mediaFile").SetInputFilesAsync(new FilePayload {Name="test-disk.bin",MimeType="application/octet-stream",Buffer=image});
    await page.WaitForFunctionAsync("document.getElementById('mediaSource').value.startsWith('upload:')");
    string imageId=await page.Locator("#mediaSource").InputValueAsync();
    await page.SelectOptionAsync("#mediaKind","Tape"); await page.FillAsync("#mediaUnit","31"); await page.ClickAsync("#mediaMount");
    await page.WaitForFunctionAsync("document.getElementById('storageMounts').textContent.includes('Tape')");
    string job=Raw([Asm("*70 1002"),Asm("stop"),(1UL<<39)|(2UL<<30)|(25UL<<12)]);
    await Upload(page,job); await page.CheckAsync("input[value=full]"); await page.ClickAsync("#run"); await Status(page,"Completed");
    await page.FillAsync("#address","4000"); await page.ClickAsync("#inspect");
    string expected=Convert.ToString((long)word,8).PadLeft(16,'0');
    await page.WaitForFunctionAsync("expected=>document.getElementById('memory').textContent.split('\\n')[0].trim().split(/\\s+/)[1]===expected",expected);
    await page.SelectOptionAsync("#mediaSource","mounted:Tape:25"); await page.ClickAsync("#mediaRead");
    await page.WaitForFunctionAsync("document.getElementById('mediaDisassembly').textContent.includes('xta 1002,stop')");
    await page.FillAsync("#mediaAddress","3000"); await page.ClickAsync("#mediaLoad");
    await page.WaitForFunctionAsync("document.getElementById('mediaMessage').textContent.includes('loaded at 3000')");
    if (!(await page.Locator("#memory").TextContentAsync())!.Split('\n')[0].Split(' ',StringSplitOptions.RemoveEmptyEntries)[1].Equals(expected)) throw new Exception("Copy to memory lost media data");
    await page.SelectOptionAsync("#mediaSource",imageId); await page.ClickAsync("#mediaMount");
    await page.WaitForFunctionAsync("document.getElementById('error').textContent.includes('already mounted')");
    if (await page.Locator("#status").TextContentAsync()!="Completed") throw new Exception("Mount error changed machine state");
    await page.ScreenshotAsync(new() {Path=Path.Combine(output,"media-disassembly.png"),FullPage=true});
    var other=await Open(context); await other.ClickAsync("#storageTab");
    if (await other.Locator($"#mediaSource option[value='{imageId}']").CountAsync()!=0) throw new Exception("Uploaded image leaked across machines");
    await other.CloseAsync();
    await page.SelectOptionAsync("#mediaSource","builtin:monsys.9"); await page.ClickAsync("#mediaRead");
    await page.WaitForFunctionAsync("window.__events.some(e=>e.type==='mediaView'&&e.data.id==='builtin:monsys.9')");
    await page.ClickAsync("#mediaUnmount");
    await page.WaitForFunctionAsync("!document.getElementById('storageMounts').textContent.includes('Tape')");
    await Upload(page,await File.ReadAllTextAsync("examples/fortran.dub")); await page.ClickAsync("#run"); await Status(page,"Completed");
    if (!(await GuestOutput(page)).Contains("HELLO, WORLD!",StringComparison.OrdinalIgnoreCase)) throw new Exception("Media operations broke source execution");
});
await Check("instruction-codec", async (page, _) =>
{
    await page.ClickAsync("#instructionTab"); await page.Locator("#instructionPane.show").WaitForAsync();
    await page.WaitForFunctionAsync("document.querySelectorAll('#instructionBits button').length===24");
    // A distinct value per syntax makes the wait observe the completed decode,
    // rather than matching the previous result while its request is still pending.
    foreach(var (syntax,register) in new[]{("autocode",15),("bemsh",14),("madlen",13)})
    {
        var view=Besm6.Assembler.Disassembly.InstructionEditor.Decode(Besm6.Assembler.Disassembly.InstructionEditor.Encode(8,register,32767));
        string text=syntax=="autocode"?view.Autocode:syntax=="bemsh"?view.Bemsh:view.Madlen;
        await page.SelectOptionAsync("#instructionSyntax",syntax); await page.FillAsync("#instructionText",text); await page.ClickAsync("#instructionAssemble");
        await page.WaitForFunctionAsync("value=>document.getElementById('instructionDecoded').textContent.includes(value)",view.Hex);
    }
    await page.FillAsync("#instructionAddress","10000"); await page.ClickAsync("#instructionEncode");
    await page.WaitForFunctionAsync("document.getElementById('instructionError').textContent.length>0");
    await page.SelectOptionAsync("#instructionWidth","48"); await page.SelectOptionAsync("#instructionRadix","16");
    await page.FillAsync("#instructionValue","FFFFFFFFFFFF");
    await page.WaitForFunctionAsync("document.getElementById('instructionDecoded').textContent.includes('HEX FFFFFFFFFFFF')");
    if(await page.Locator("#instructionBits button").CountAsync()!=48) throw new Exception("Missing word halves");
    await page.Locator("#instructionBits button").First.ClickAsync();
    await page.WaitForFunctionAsync("document.getElementById('instructionDecoded').textContent.includes('HEX 7FFFFFFFFFFF')");
    await page.SelectOptionAsync("#instructionHalf","1"); await page.SelectOptionAsync("#instructionOpcode","8");
    await page.FillAsync("#instructionRegister","3"); await page.FillAsync("#instructionAddress","00010"); await page.ClickAsync("#instructionEncode");
    await page.WaitForFunctionAsync("document.getElementById('instructionDecoded').textContent.includes('HEX 7FFFFF308008')");
    await page.ScreenshotAsync(new(){Path=Path.Combine(output,"instruction-codec.png"),FullPage=true});
});
await Check("machine-models-and-registers", async (page, _) =>
{
    await Upload(page,Raw([Asm("xta 1004, atx 1005"),Asm("uj 1000"),0UL,0UL,0x123456789ABCUL]));
    await SelectProfile(page, "buffered"); await page.CheckAsync("input[value=full]"); await page.CheckAsync("#autoRefresh");
    await page.FillAsync("#instructionLimit","1000000000"); await page.ClickAsync("#run"); await Status(page,"Running");
    await page.WaitForFunctionAsync("document.getElementById('machineRegisters').textContent.includes('БРЗ') && document.getElementById('machineRegisters').textContent.includes('БРС')");
    await page.ClickAsync("#stop"); await Status(page,"Halted"); await page.ClickAsync("#reset"); await Status(page,"Idle");
    await page.ClickAsync("#editorTab"); await page.ClickAsync("#machineTemplate");
    await page.WaitForFunctionAsync("document.getElementById('sourceText').value.includes('memoryWords')");
    await SelectProfile(page, "supervisor-functional"); await page.CheckAsync("input[value=debug]");
    await page.ClickAsync("#sourceRun"); await Status(page,"Paused"); await page.ClickAsync("#step");
    await page.WaitForFunctionAsync("document.getElementById('instructionCount').textContent==='1 instruction'");
    await page.ClickAsync("#resume"); await Status(page,"Completed");
    if(!(await page.Locator("#machineStateInfo").TextContentAsync())!.Contains("Functional")) throw new Exception("Functional owner was not selected");
    await page.ClickAsync("#sourceLoad");
    await SelectProfile(page, "supervisor-hardware"); await page.CheckAsync("input[value=full]");
    await page.ClickAsync("#run"); await Status(page,"Completed");
    await page.WaitForFunctionAsync("document.getElementById('machineStateInfo').textContent.includes('Hardware') && document.getElementById('machineRegisters').textContent.includes('БРЧ[3]') && document.getElementById('machineRegisters').textContent.includes('M17 ') && document.getElementById('machineRegisters').textContent.includes('M23 ')");
    await page.Locator("#extendedState").ScrollIntoViewIfNeededAsync();
    await page.ScreenshotAsync(new(){Path=Path.Combine(output,"machine-registers.png"),FullPage=true});
});
await Check("machine-format-selection", async (page, _) =>
{
    await SelectProfile(page, "supervisor-hardware");
    await Upload(page);
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-hardware") throw new Exception("DUB upload changed the selected mode");
    await SelectProfile(page, "supervisor-functional");
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-functional") throw new Exception("Mode selection failed");
    await page.ClickAsync("#run");
    await Status(page,"Completed");
    await page.ClickAsync("#editorTab");
    await page.FillAsync("#sourceText", tiny);
    await page.CheckAsync("input[value=full]"); await page.ClickAsync("#sourceRun"); await Status(page,"Completed");
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-functional") throw new Exception("DUB text changed the selected mode");
    await page.ClickAsync("#machineTemplate");
    await page.WaitForFunctionAsync("document.getElementById('sourceText').value.includes('memoryWords')");
    await SelectProfile(page, "dubna");
    await page.ClickAsync("#sourceRun"); await Status(page,"Completed");
    if (await page.Locator("#machineModel").InputValueAsync() != "supervisor-functional") throw new Exception("JSON text retained Dubna");
    if (!string.IsNullOrEmpty(await page.Locator("#error").TextContentAsync())) throw new Exception("Compatible job failed");
});
await Check("supervisor-default-template", async (page, _) =>
{
    await SelectProfile(page, "supervisor-hardware");
    if (!await page.Locator("#run").IsDisabledAsync()) throw new Exception("Mode selection should not inject a machine JSON job");
    if (!(await page.Locator("#fileName").InnerTextAsync()).Contains("No file selected")) throw new Exception("Mode selection replaced the empty job slot");
    await page.ClickAsync("#examplesTab");
    await page.WaitForFunctionAsync("document.querySelector('#exampleSelect option[value=\"machines/supervisor-hardware.json\"]')");
    await page.SelectOptionAsync("#exampleSelect","machines/supervisor-hardware.json");
    await page.WaitForFunctionAsync("document.getElementById('fileName').textContent==='machines/supervisor-hardware.json' && !document.getElementById('run').disabled");
    if(!await page.Locator("input[value=full]").IsCheckedAsync()) throw new Exception("Default supervisor should be ready for full execution");
    await page.ClickAsync("#run"); await Status(page,"Completed");
    await page.WaitForFunctionAsync("document.getElementById('machineRegisters').textContent.includes('БРЧ[3]')");
    if(!string.IsNullOrEmpty(await page.Locator("#error").TextContentAsync())) throw new Exception("Default supervisor failed");
});
await Check("memory-decode", async (page, _) =>
{
    await page.CheckAsync("input[value=debug]");
    await Upload(page); await page.ClickAsync("#run"); await Status(page,"Paused");
    await page.FillAsync("#address","1000"); await page.ClickAsync("#inspect");
    await page.WaitForFunctionAsync("document.getElementById('memory').textContent.startsWith('01000  ') && document.getElementById('memory').textContent.includes('atx 1234')");
    string[] before=(await page.Locator("#memory").TextContentAsync())!.Split('\n').Select(line => string.Join(" ",line.Split(' ',StringSplitOptions.RemoveEmptyEntries).Take(2))).ToArray();
    await page.UncheckAsync("#decodeMemory");
    await page.WaitForFunctionAsync("window.__events.findLast(e=>e.type==='memory').data.words[0].disassembly===null");
    string[] after=(await page.Locator("#memory").TextContentAsync())!.Split('\n').Select(line => string.Join(" ",line.Split(' ',StringSplitOptions.RemoveEmptyEntries).Take(2))).ToArray();
    if(!before.SequenceEqual(after) || (await page.Locator("#memory").TextContentAsync())!.Contains("atx")) throw new Exception("Decode toggle changed raw memory");
});
await Check("layout", async (page, _) =>
{
    await page.CheckAsync("input[value=debug]");
    await Upload(page); await page.ClickAsync("#run"); await Status(page, "Paused");
    foreach (var (width, height) in new[] { (1440,900), (1280,720), (1024,768), (768,1024), (390,844), (320,740) })
    {
        await page.SetViewportSizeAsync(width, height);
        await page.ScreenshotAsync(new() { Path = Path.Combine(output, $"layout-{width}.png"), FullPage = true });
        var metrics = await page.EvaluateAsync<JsonElement>("""
        (()=>({width:innerWidth,scrollWidth:document.documentElement.scrollWidth,height:document.documentElement.scrollHeight,
          overflow:[...document.querySelectorAll('body *')].filter(e=>{const r=e.getBoundingClientRect();return r.width>0&&(r.right>innerWidth+1||r.left< -1)}).map(e=>e.id||e.tagName).slice(0,20),
          unlabeled:[...document.querySelectorAll('input,select')].filter(e=>e.type!=='radio'&&!e.labels?.length&&!e.getAttribute('aria-label')).map(e=>e.id),
          panels:[...document.querySelectorAll('main>.row>section')].map(e=>{const r=e.getBoundingClientRect();return {x:r.x,y:r.y,width:r.width,height:r.height}})}))()
        """);
        Console.WriteLine("LAYOUT " + metrics);
        layouts.Add(metrics);
        if (metrics.GetProperty("scrollWidth").GetInt32() > width || metrics.GetProperty("overflow").GetArrayLength() > 0)
            throw new Exception("Horizontal overflow at " + width);
        if (metrics.GetProperty("unlabeled").GetArrayLength() > 0) throw new Exception("Unlabeled form controls");
        var panels = metrics.GetProperty("panels");
        if (panels.GetArrayLength() != 2) throw new Exception("Expected exactly two workspace columns");
        if (width >= 768 && panels[0].GetProperty("y").GetDouble() != panels[1].GetProperty("y").GetDouble())
            throw new Exception("Workspace columns are not side by side");
        if (width >= 768 && !await page.EvaluateAsync<bool>("(()=>{const j=document.querySelector('.job-panel').getBoundingClientRect();const r=document.getElementById('registers').getBoundingClientRect();const p=document.querySelector('.control-panel').getBoundingClientRect();return j.height<330&&r.bottom<=p.bottom})()"))
            throw new Exception("Job hides registers at " + width + ": " + await page.EvaluateAsync<string>("JSON.stringify((()=>{const j=document.querySelector('.job-panel').getBoundingClientRect();const r=document.getElementById('registers').getBoundingClientRect();const p=document.querySelector('.control-panel').getBoundingClientRect();const l=document.getElementById('launchPlanPanel').getBoundingClientRect();return {job:j.height,registersBottom:r.bottom,panelBottom:p.bottom,plan:l.height}})())"));
        if (!await page.EvaluateAsync<bool>("document.querySelector('.control-panel').contains(document.getElementById('jobHeading')) && document.querySelector('.control-panel').contains(document.getElementById('registers')) && document.querySelector('.control-panel').contains(document.getElementById('memory'))"))
            throw new Exception("Job and machine state must be in the left column");
        if (await page.Locator(".job-options").EvaluateAsync<int>("e=>new Set([...e.children].map(c=>c.getBoundingClientRect().left)).size") != 1)
            throw new Exception("Job fields must use a single column");
    }
    foreach (int width in new[] { 1440, 768, 320 })
    {
        await page.SetViewportSizeAsync(width, 900);
        foreach (string tab in new[] { "panelTab", "editorTab", "storageTab", "terminalTab", "punchTab", "cardTab", "instructionTab" })
        {
            await page.ClickAsync("#" + tab);
            await page.WaitForFunctionAsync("tab=>document.querySelector(document.getElementById(tab).dataset.bsTarget).classList.contains('show')", tab);
            if (await page.EvaluateAsync<int>("document.documentElement.scrollWidth") > width) throw new Exception("Horizontal overflow on " + tab + " at " + width);
        }
    }
    await page.ClickAsync("#printTab");
    await page.EvaluateAsync("document.getElementById('error').textContent='x'.repeat(2000); document.getElementById('fileName').textContent='long'.repeat(80)+'.dub'; document.getElementById('printOutput').textContent='0123456789'.repeat(20)+'\\n'+'Second line';");
    if (await page.EvaluateAsync<int>("document.documentElement.scrollWidth") > 320) throw new Exception("Long content breaks mobile layout");
    if (await page.Locator("#printOutput").EvaluateAsync<string>("e=>getComputedStyle(e).whiteSpace") != "pre") throw new Exception("Fixed width output wraps");
    await page.ScreenshotAsync(new() { Path = Path.Combine(output, "long-content-mobile.png"), FullPage = true });
});
await Check("accessibility", async (page, _) =>
{
    await page.CheckAsync("input[value=debug]");
    await Upload(page); await page.ClickAsync("#run"); await Status(page, "Paused");
    string axePath = Path.Combine(output, "axe.min.js");
    if (!File.Exists(axePath))
    {
        using var http = new HttpClient();
        await File.WriteAllTextAsync(axePath, await http.GetStringAsync("https://cdn.jsdelivr.net/npm/axe-core@4.10.3/axe.min.js"));
    }
    await page.AddScriptTagAsync(new() { Path = axePath });
    var audits = new List<object>();
    foreach (string tab in new[] { "panelTab", "printTab", "cardTab", "examplesTab", "editorTab", "storageTab", "terminalTab", "punchTab", "instructionTab" })
    {
        await page.ClickAsync("#" + tab);
        var violations = await page.EvaluateAsync<JsonElement>("async()=>{const result=await axe.run(document,{runOnly:{type:'tag',values:['wcag2a','wcag2aa','wcag21a','wcag21aa']}});return result.violations.map(v=>({id:v.id,impact:v.impact,description:v.description,nodes:v.nodes.map(n=>({target:n.target,summary:n.failureSummary}))}));}");
        audits.Add(new { tab, violations });
        await File.WriteAllTextAsync(Path.Combine(output, "accessibility.json"), JsonSerializer.Serialize(audits, new JsonSerializerOptions { WriteIndented = true }));
        if (violations.GetArrayLength() > 0) throw new Exception("Accessibility violations on " + tab + ": " + violations);
    }
});
await File.WriteAllTextAsync(Path.Combine(output, "results.json"), JsonSerializer.Serialize(new { results, errors, layouts }, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine("Browser errors: " + JsonSerializer.Serialize(errors));
Environment.ExitCode = failures > 0 || errors.Count > 0 ? 1 : 0;
