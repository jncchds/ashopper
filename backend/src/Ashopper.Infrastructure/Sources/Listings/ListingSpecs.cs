using System.Globalization;
using System.Text.RegularExpressions;

namespace Ashopper.Infrastructure.Sources.Listings;

/// <summary>
/// Maps what shops print about PC parts (Polish spec names, free-text titles) to the canonical attribute keys of
/// <c>ReferenceData</c>. Only what the page states, or what the model number settles (a CPU's socket), is used. Anything
/// else is left out, and a requirement on it then doesn't match.
/// </summary>
public static class ListingSpecs
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>The attributes, or null when the item doesn't belong in the category (laptop RAM, UPS, external drive...).</summary>
    public static Dictionary<string, string>? Read(string categorySlug, ListingItem item)
    {
        var a = new Dictionary<string, string>();
        var ok = categorySlug switch
        {
            "pc-cpu" => Cpu(item, a),
            "pc-motherboard" => Motherboard(item, a),
            "pc-ram" => Ram(item, a),
            "pc-gpu" => Gpu(item, a),
            "pc-ssd" => Ssd(item, a),
            "pc-psu" => Psu(item, a),
            _ => false,
        };
        return ok ? a : null;
    }

    private static bool Cpu(ListingItem i, Dictionary<string, string> a)
    {
        Set(a, "socket", Socket(Feature(i, "Gniazdo procesora", "Typ gniazda")) ?? Socket(i.Name) ?? SocketOfCpu(i.Name));
        Set(a, "cores", Number(Feature(i, "Liczba rdzeni")));
        Set(a, "threads", Number(Feature(i, "Liczba wątków")));
        return true;
    }

    private static bool Motherboard(ListingItem i, Dictionary<string, string> a)
    {
        var socket = Socket(Feature(i, "Gniazdo procesora")) ?? Socket(i.Name);
        Set(a, "socket", socket);
        Set(a, "chipset", Group($"{Feature(i, "Chipset", "Chipset płyty")} {i.Name}", @"\b([ABHQWXZ]\d{3}E?)(?=M?\b|[- ])")?.ToUpperInvariant());

        var format = Feature(i, "Format", "Standard płyty", "Rodzaj płyty głównej") ?? "";
        Set(a, "form_factor",
            Has(format, @"itx") ? "ITX"
            : Has(format, @"e-?atx|extended") ? null
            : Has(format, @"m-?atx|micro") ? "mATX"
            : Has(format, @"\batx\b") ? "ATX" : null);

        Set(a, "memory_type", MemoryType($"{Feature(i, "Standard pamięci", "Rodzaj pamięci")} {i.Name}")
            // These sockets take one memory generation only; LGA1700 boards come with either.
            ?? socket switch { "AM4" => "DDR4", "AM5" or "LGA1851" => "DDR5", _ => null });
        if (Has(i.Name, @"wi-?fi"))
            a["wifi"] = "true";
        return true;
    }

    private static bool Ram(ListingItem i, Dictionary<string, string> a)
    {
        if (Has($"{i.Kind} {i.Name}", @"so-?dimm|laptop|notebook|\bl?r-?dimm\b|registered|\becc\b")
            || Feature(i, "Kompatybilność") is { } use && !Has(use, @"\bpc\b"))
            return false;

        Set(a, "memory_type", MemoryType($"{Feature(i, "Rodzaj pamięci", "Typ pamięci", "Typ pamięci RAM")} {i.Name}"));
        Set(a, "capacity_gb", Gigabytes(Feature(i, "Pojemność całkowita", "Pojemność łączna", "Pamięć RAM")) ?? Gigabytes(i.Name));
        Set(a, "modules", Number(Feature(i, "Liczba modułów")) ?? Group(i.Name, @"\b(\d)\s?x\s?\d+\s?GB"));
        Set(a, "speed_mts", Group($"{Feature(i, "Taktowanie", "Częstotliwość pracy [MHz]", "Częstotliwość zegara")}", @"(\d{4,5})")
            ?? Group(i.Name, @"\b(\d{4,5})\s?(?:MHz|MT/s)"));
        Set(a, "cas_latency", Group($"{Feature(i, "Opóźnienie")} {i.Name}", @"\bCL\s?(\d{2})\b"));
        if (Has(i.Name, @"\ba?rgb\b"))
            a["rgb"] = "true";
        return a.ContainsKey("memory_type") && a.ContainsKey("capacity_gb");
    }

    private static bool Gpu(ListingItem i, Dictionary<string, string> a)
    {
        var model = GpuModel(Feature(i, "Układ graficzny", "Rodzaj chipsetu")) ?? GpuModel(i.Name);
        Set(a, "gpu_model", model);
        var text = $"{Feature(i, "Producent chipsetu graficznego")} {model} {i.Name}";
        Set(a, "gpu_vendor",
            Has(text, @"nvidia|geforce|\b(rtx|gtx|gt)\b") ? "NVIDIA"
            : Has(text, @"\bamd\b|radeon|\brx\b") ? "AMD"
            : Has(text, @"\bintel\b|\barc\b") ? "Intel" : null);
        Set(a, "vram_gb", Gigabytes(Feature(i, "Pamięć", "Ilość pamięci RAM", "Pamięć grafiki")) ?? Gigabytes(i.Name));
        Set(a, "length_mm", Number(Feature(i, "Długość karty")));
        return a.ContainsKey("gpu_model") || a.ContainsKey("vram_gb");
    }

    /// <summary>"GeForce RTX 5070 Ti", "Radeon™ RX 9070 XT", "RTX5060" → "RTX 5070 Ti", "RX 9070 XT", "RTX 5060".</summary>
    public static string? GpuModel(string? text)
    {
        if (text is null)
            return null;
        var m = Regex.Match(text, @"\b(RTX|GTX|GT|RX)\s?(\d{3,4})(?:\s?(Ti|XTX|XT|GRE))?(?:\s?(SUPER))?\b", Opt);
        if (m.Success)
        {
            var suffix = m.Groups[3].Value.ToUpperInvariant() switch { "" => "", "TI" => " Ti", var s => " " + s };
            return $"{m.Groups[1].Value.ToUpperInvariant()} {m.Groups[2].Value}{suffix}{(m.Groups[4].Success ? " SUPER" : "")}";
        }
        return Group(text, @"\bArc\s?(?:Pro\s?)?([AB]\d{2,3})\b") is { } arc ? "Arc " + arc.ToUpperInvariant() : null;
    }

    private static bool Ssd(ListingItem i, Dictionary<string, string> a)
    {
        var link = $"{Feature(i, "Interfejs", "Złącza")} {i.Name}";
        if (Has($"{i.Kind} {Feature(i, "Rodzaj")} {link}", @"zewn[eę]trzny|przeno[sś]ny|portable|\busb\b|\bhdd\b"))
            return false;

        Set(a, "capacity_gb", Gigabytes(Feature(i, "Pojemność", "Pojemność dysku", "Pamięć")) ?? Gigabytes(i.Name));
        var generation = Group(link, @"(?:pci-?e(?:xpress)?\s*(?:x4\s*)?(?:nvme\s*)?(?:gen\.?\s*)?|\bgen\.?\s*)([345])(?:\.0)?\b");
        Set(a, "interface", Has(link, @"\bsata\b") ? "SATA" : generation is not null ? $"PCIe {generation}.0" : null);

        var format = $"{Feature(i, "Format dysku", "Format")} {link}";
        Set(a, "form_factor",
            Has(format, @"\b22(30|42|60|110)\b") ? null // shorter or longer M.2 sticks
            : Has(format, @"\bm\.?2\b") ? "M.2 2280"
            : Has(format, @"2[.,]5") ? "2.5\"" : null);
        Set(a, "read_mbs", Number(Feature(i, "Prędkość odczytu", "Szybkość odczytu")));
        return a.ContainsKey("capacity_gb");
    }

    private static bool Psu(ListingItem i, Dictionary<string, string> a)
    {
        if (Has(i.Name, @"\bups\b|awaryjn|laptop|notebook"))
            return false;
        Set(a, "wattage", Number(Feature(i, "Moc")) ?? Group(i.Name, @"\b(\d{3,4})\s?W\b"));

        var grade = Group($"{Feature(i, "Certyfikat", "Certyfikat sprawności")} {i.Name}", @"\b(bronze|gold|platinum|titanium)\b");
        Set(a, "efficiency", grade is null ? null : "80+ " + CultureInfo.InvariantCulture.TextInfo.ToTitleCase(grade.ToLowerInvariant()));

        var cables = Feature(i, "Typ okablowania", "Styl konstrukcji") ?? "";
        Set(a, "modular",
            Has(cables, "niemodu") ? "Non"
            : Has(cables, "p[oó]ł|semi|częściow") ? "Semi"
            : Has(cables, "modu") ? "Full" : null);

        var atx = Group($"{Feature(i, "Standard", "Standard/Format")} {i.Name}", @"\bATX\s?v?(\d\.\d)");
        Set(a, "atx_version", atx is null ? null : atx.StartsWith('2') ? "2.x" : atx);
        return a.ContainsKey("wattage");
    }

    /// <summary>First of these specs the page states; shops fill gaps with "Brak danych", "ND" or "Inne".</summary>
    private static string? Feature(ListingItem i, params string[] names)
    {
        foreach (var name in names)
            if (i.Features.TryGetValue(name, out var v) && v.Trim() is { Length: > 0 } value && !Has(value, @"^(brak danych|nd|inne|inny|-)$"))
                return value;
        return null;
    }

    private static string? Socket(string? text)
    {
        if (text is null)
            return null;
        return Group(text, @"\b(AM[45])\b")?.ToUpperInvariant()
            ?? (Group(text, @"(?:LGA|socket)\s?-?(1700|1851)\b") is { } lga ? "LGA" + lga : null);
    }

    /// <summary>Desktop CPUs by model number. Copes with "Ryzen77800X3D", which MediaMarkt really prints.</summary>
    private static string? SocketOfCpu(string name)
    {
        if (Has(name, "threadripper|epyc|xeon"))
            return null;
        if (Group(name, @"ryzen\D{0,4}[3579]?\s*([1-9])\d{3}(?!\d)") is { } series)
            return series[0] <= '5' ? "AM4" : "AM5";
        if (Has(name, @"core\D{0,4}ultra\s*[3579]\s*2\d{2}(?!\d)"))
            return "LGA1851";
        return Has(name, @"\bi[3579][\s-]*1[234]\d{3}(?!\d)") ? "LGA1700" : null;
    }

    private static string? MemoryType(string text) => Group(text, @"(?<!G)\b(DDR[45])")?.ToUpperInvariant();

    /// <summary>"32 GB" → 32, "1TB" → 1000, "1,92 TB" → 1920. A kit ("2x16GB") without a total is multiplied out.</summary>
    private static string? Gigabytes(string? text)
    {
        if (text is null)
            return null;
        var total = Regex.Match(text, @"(?<![\dx.,]|x\s)(\d+(?:[.,]\d+)?)\s?(TB|GB)\b", Opt);
        if (total.Success)
            return Format(Parse(total.Groups[1].Value) * (total.Groups[2].Value.Equals("TB", StringComparison.OrdinalIgnoreCase) ? 1000 : 1));
        var kit = Regex.Match(text, @"\b(\d)\s?x\s?(\d+)\s?GB\b", Opt);
        return kit.Success ? Format(Parse(kit.Groups[1].Value) * Parse(kit.Groups[2].Value)) : null;
    }

    /// <summary>First number in the text: "16 rdzeni" → 16, "8.00" → 8, "14 700 MB/s" → 14700.</summary>
    private static string? Number(string? text)
    {
        if (text is null)
            return null;
        var m = Regex.Match(Regex.Replace(text, @"(?<=\d)[\s\u00a0](?=\d{3}\b)", ""), @"\d+(?:[.,]\d+)?");
        return m.Success ? Format(Parse(m.Value)) : null;
    }

    private static decimal Parse(string s) => decimal.Parse(s.Replace(',', '.'), CultureInfo.InvariantCulture);
    private static string Format(decimal d) => d.ToString("0.###", CultureInfo.InvariantCulture);
    private static bool Has(string text, string pattern) => Regex.IsMatch(text, pattern, Opt);
    private static string? Group(string text, string pattern) => Regex.Match(text, pattern, Opt) is { Success: true } m ? m.Groups[1].Value : null;

    private static void Set(Dictionary<string, string> a, string key, string? value)
    {
        if (value is { Length: > 0 })
            a[key] = value;
    }
}
