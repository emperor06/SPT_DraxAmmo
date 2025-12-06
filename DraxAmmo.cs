using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Hideout;
using SPTarkov.Server.Core.Models.Enums.Hideout;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Services;
using SPTarkov.Server.Core.Services.Mod;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using IOPath = System.IO.Path;

namespace DraxAmmo;

/**
 * Based on SALCO's Multi Ammo Pack, which I use to port my old mod to SPT 4.
 * Added caliber polymorphism: a given bullet can chamber multiple calibers.
 * v2.0.0: code moved to C# for SPT 4, added 12mort, 545x39D, 556x45D, 57x28D, 762DR, 762DS, 762x39D, 9x19D.
 * v2.0.1: added 86.70D, tweaks on ammo based on new added ammo in the game.
 * v2.0.2: added 127x99D (50 BMG)
 * v2.0.3: added 45ACPD, 300BLKD, 68x51D, 127x33D
 * v2.0.4: added 23x75D, 357D, 127x55D, reduced crafting time, removed useless recipes
 */
public record ModMetadata : AbstractModMetadata
{
    public const string MOD_VERSION                                    = "2.0.4";
    public override string ModGuid                      { get; init; } = "com.draxar.draxammo";
    public override string Name                         { get; init; } = "DraxAmmo";
    public override string Author                       { get; init; } = "Drax";
    public override List<string>? Contributors          { get; init; } = ["Megan Rain"];
    public override SemanticVersioning.Version Version  { get; init; } = new(MOD_VERSION);
    public override SemanticVersioning.Range SptVersion { get; init; } = new("~4.0.4");
    public override string? License                     { get; init; } = "IV";
    public override string? Url                         { get; init; }
    public override bool? IsBundleMod                   { get; init; } = false;
    public override Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public override List<string>? Incompatibilities     { get; init; }
}

public class InvalidIdException : Exception { }
public class InvalidRecipeException(string message) : Exception(message) { }

public sealed class AmmoConfigRoot { [JsonPropertyName("items")] public List<AmmoConfigItem> Items { get; set; } = []; }

public sealed class AmmoConfigItem
{
    public bool   Enabled              { get; set; } = true;
    public string NewId                { get; set; } = string.Empty;
    public string SourceTpl            { get; set; } = string.Empty;
    public string ParentId             { get; set; } = string.Empty;
    public string HandbookParentId     { get; set; } = string.Empty;
    public int    HandbookPriceRoubles { get; set; }

    public Dictionary<string, LocaleDetails> Locales { get; set; } = [];
    public Dictionary<string, JsonElement>?  Props { get; set; }
    public List<string>?                     CompatibleWith { get; set; }
    public List<AmmoConfigRecipe>?           Recipes { get; set; }

    [JsonIgnore]
    public string? SourceFile { get; set; }
}

public sealed class AmmoConfigRecipeRequirement
{
    public string  Type          { get; set; } = "Item";
    public string? TemplateId    { get; set; }
    public int?    Count         { get; set; } = 1;
    public int?    AreaType      { get; set; } = ((int)HideoutAreas.Workbench);
    public int?    RequiredLevel { get; set; } = 2;
}

public sealed class AmmoConfigRecipe
{
    public string Id             { get; set; } = string.Empty;
    public int    Count          { get; set; } = 1;
    public double ProductionTime { get; set; } = 3600;
    public List<AmmoConfigRecipeRequirement>? Requirements { get; set; }
}

[Injectable(TypePriority = OnLoadOrder.PostDBModLoader + 1)]
public class DraxAmmo(
    CustomItemService customItemService,
    DatabaseService   databaseService
) : IOnLoad
{
    private const string AnsiPurple = "\u001b[38;2;108;0;179m"; // #6c00b3
    private const string AnsiReset  = "\u001b[0m";
    private readonly HashSet<string> SeenIds = new(StringComparer.Ordinal);

    public Task OnLoad()
    {
        bool hadErrors = false;
        int created = 0;

        try {
            var items = LoadAllConfigItems();

            foreach (var item in items) {
                if (!item.Enabled) continue;

                var errors = Validate(item);
                if (errors.Count > 0) { hadErrors = true; Console.WriteLine($"[MAP][CFG-ERR] {item.SourceFile}: {string.Join("; ", errors)}"); continue; }
                if (!SeenIds.Add(item.NewId)) { hadErrors = true; Console.WriteLine($"[MAP][CFG-ERR] Duplicate newId {item.NewId} ({item.SourceFile})"); continue; }

                var details = new NewItemFromCloneDetails {
                    ItemTplToClone       = item.SourceTpl,
                    ParentId             = item.ParentId,
                    NewId                = item.NewId,
                    HandbookParentId     = item.HandbookParentId,
                    HandbookPriceRoubles = item.HandbookPriceRoubles,
                    Locales              = item.Locales,
                    OverrideProperties   = BuildProps(item)
                };

                try {
                    customItemService.CreateItemFromClone(details);
                    created++;

                    HashSet<MongoId> compatibleCalibers = [];
                    compatibleCalibers.Add(new MongoId(item.SourceTpl));
                    if (item.CompatibleWith != null)
                        foreach (string cal in item.CompatibleWith)
                            compatibleCalibers.Add(new MongoId(cal));
                    PatchSlotFilters_MongoId(databaseService, compatibleCalibers, item.NewId);
                    
                    if (item.Recipes != null)
                        AddRecipes(databaseService, item.Recipes, item.NewId);
                }
                catch (Exception ex) {
                    hadErrors = true;
                    Console.WriteLine($"[MAP][ERR] {item.SourceFile} newId={item.NewId}: {ex.Message}");
                    continue;
                }
            }
        }
        catch (Exception ex) { hadErrors = true; Console.WriteLine($"[MAP][ERR] Fatal during load: {ex.Message}"); }

        if (!hadErrors && created > 0)
            Console.WriteLine($"{AnsiPurple}[DRAX] DraxAmmo was successfully loaded.{AnsiReset}");

        return Task.CompletedTask;
    }

    private static List<AmmoConfigItem> LoadAllConfigItems()
    {
        var result = new List<AmmoConfigItem>();
        var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        var cfgDir = GetConfigDir();

        // 1) ammo.json first (if present)
        var ammoPath = IOPath.Combine(cfgDir, "ammo.json");
        if (File.Exists(ammoPath))
            TryAddFromFile(ammoPath, result, opts);

        // 2) any other *.json directly in config\ (no items-subfolder)
        foreach (var file in Directory.EnumerateFiles(cfgDir, "*.json", SearchOption.TopDirectoryOnly)
                                      .Where(f => !IOPath.GetFileName(f).Equals("ammo.json", StringComparison.OrdinalIgnoreCase))
                                      .OrderBy(f => IOPath.GetFileName(f), StringComparer.OrdinalIgnoreCase))
        {
            TryAddFromFile(file, result, opts);
        }
        return result;
    }

    private static string GetConfigDir()
    {
        var dllDir = IOPath.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory;
        var cfg = IOPath.Combine(dllDir, "config");
        if (Directory.Exists(cfg)) return cfg;
        // fallback: parent folders
        var up1 = IOPath.Combine(dllDir, "..", "config"); if (Directory.Exists(up1)) return up1;
        var up2 = IOPath.Combine(dllDir, "..", "..", "config"); if (Directory.Exists(up2)) return up2;
        return cfg;
    }

    private static void TryAddFromFile(string path, List<AmmoConfigItem> sink, JsonSerializerOptions opts)
    {
        try {
            var json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });

            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array) {
                var root = JsonSerializer.Deserialize<AmmoConfigRoot>(json, opts);
                if (root?.Items != null && root.Items.Count > 0)
                    foreach (var it in root.Items) {
                        it.SourceFile = IOPath.GetFileName(path);
                        sink.Add(it);
                    }
            }
        }
        catch (Exception ex) {
            Console.WriteLine($"[MAP][CFG-ERR] Failed to parse {IOPath.GetFileName(path)}: {ex.Message}");
        }
    }

    public static bool IsGoodId(string? id) { return !string.IsNullOrWhiteSpace(id) && Regex.IsMatch(id, @"^[0-9A-Fa-f]{24}$"); }

    private static List<string> Validate(AmmoConfigItem c)
    {
        var errs = new List<string>();
        if (!IsGoodId(c.NewId))             errs.Add("newId must be 24-char hex");
        if (!IsGoodId(c.SourceTpl))         errs.Add("sourceTpl must be 24-char hex");
        if (!IsGoodId(c.ParentId))          errs.Add("parentId required");
        if (!IsGoodId(c.HandbookParentId))  errs.Add("handbookParentId required");
        if (c.HandbookPriceRoubles <= 0)    errs.Add("handbookPriceRoubles must be > 0");
        if (c.Locales == null || !c.Locales.TryGetValue("en", out var en) || en == null) errs.Add("locales.en required");
        if (c.CompatibleWith != null)
            foreach (var tpl in c.CompatibleWith)
                if (!IsGoodId(tpl))         errs.Add($"CompatibleWith contains invalid template ID: {tpl}");

        return errs;
    }

    private static TemplateItemProperties BuildProps(AmmoConfigItem c)
    {
        var p = new TemplateItemProperties();
        if (c.Props == null) return p;

        var t = typeof(TemplateItemProperties);
        foreach (var kv in c.Props) {
            var prop = t.GetProperty(kv.Key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop == null || !prop.CanWrite) continue;
            try {
                object? value = null;
                var target = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                switch (kv.Value.ValueKind) {
                    case JsonValueKind.Number:
                        if      (target == typeof(int))    value = kv.Value.GetInt32();
                        else if (target == typeof(long))   value = kv.Value.GetInt64();
                        else if (target == typeof(float))  value = kv.Value.GetSingle();
                        else if (target == typeof(double)) value = kv.Value.GetDouble();
                        else                               value = kv.Value.GetDouble();
                        break;
                    case JsonValueKind.String: value = kv.Value.GetString(); break;
                    case JsonValueKind.True:
                    case JsonValueKind.False:  if (target == typeof(bool)) value = kv.Value.GetBoolean(); break;
                    case JsonValueKind.Object:
                        value = JsonSerializer.Deserialize(kv.Value.GetRawText(), prop.PropertyType);
                        break;
                    default: continue;
                }
                if (value != null) prop.SetValue(p, value);
            }
            catch { }
        }
        return p;
    }

    private static int PatchSlotFilters_MongoId(DatabaseService db, IEnumerable<MongoId> calibers, string newTpl)
    {
        var items = db.GetItems();
        if (items == null) return 0;
        
        var newAmmo = new MongoId(newTpl);
        int added = 0;

        foreach (var kv in items) {
            var ti = kv.Value; if (ti == null) continue;
            var props = ti.Properties; if (props == null) continue;
            added += PatchSlotsCollection(ti.Id, props.Slots, calibers, newAmmo);
            added += PatchSlotsCollection(ti.Id, props.Chambers, calibers, newAmmo);
            added += PatchSlotsCollection(ti.Id, props.Cartridges, calibers, newAmmo);
        }
        return added;
    }

    private static int PatchSlotsCollection(string itemId, IEnumerable<Slot>? slots, IEnumerable<MongoId> calibers, MongoId newAmmo)
    {
        if (slots == null) return 0;
        
        int added = 0;
        foreach (var slot in slots) {
            var sp = slot?.Properties;
            if (sp?.Filters == null) continue;
            
            foreach (var f in sp.Filters) {
                if (f?.Filter == null) continue;

                var filter = f.Filter as HashSet<MongoId> ?? new HashSet<MongoId>(f.Filter);
                if (filter.Overlaps(calibers) && !filter.Contains(newAmmo)) {
                    filter.Add(newAmmo);
                    f.Filter = filter;
                    added++;
                }
            }
        }
        return added;
    }

#pragma warning disable CS8602 // C# is completely unable to understand what a null check is.
#pragma warning disable CS8604 // same
    private HideoutProduction CreateRecipe(AmmoConfigRecipe rec, string output)
    {
        if (!IsGoodId(rec.Id))
            throw new InvalidIdException();

        if (!SeenIds.Add(rec.Id))
            throw new InvalidRecipeException($"id '{rec.Id}' has already been used.");

        if (rec.Requirements?.Count == 0)
            throw new InvalidRecipeException("a recipe must have requirements.");

        int ItemsCount = 0;
        List<Requirement> reqs = [];
        foreach (var r in rec.Requirements) {
            if (r.Type == "Item") {
                ItemsCount++;
                if (!IsGoodId(r.TemplateId))
                    throw new InvalidRecipeException($"invalid ingredient TemplateId '{r.TemplateId}'");

                reqs.Add(new Requirement {
                    TemplateId         = r.TemplateId,
                    Count              = r.Count,
                    IsEncoded          = false,
                    IsFunctional       = false,
                    IsSpawnedInSession = false,
                    Type = r.Type,
                });
            }
            else if (r.Type == "Tool") {
                if (!IsGoodId(r.TemplateId))
                    throw new InvalidRecipeException($"invalid ingredient TemplateId '{r.TemplateId}'");

                reqs.Add(new Requirement {
                    TemplateId = r.TemplateId,
                    Type = r.Type,
                });
            }
            else if (r.Type == "Area") {
                reqs.Add(new Requirement {
                    AreaType = r.AreaType,
                    RequiredLevel = r.RequiredLevel,
                    Type = r.Type,
                });
            }
        }

        if (ItemsCount == 0)
            throw new InvalidRecipeException($"recipe has no item ingredient.");

        return new HideoutProduction {
            Id                   = rec.Id,
            AreaType             = HideoutAreas.Workbench,
            EndProduct           = new MongoId(output),
            Count                = rec.Count,
            ProductionTime       = rec.ProductionTime,
            Requirements         = reqs,
            IsEncoded            = false,
            Locked               = false,
            Continuous           = false,
            IsCodeProduction     = false,
            ProductionLimitCount = 0,
            NeedFuelForAllProductionTime = false
        };
    }
#pragma warning restore CS8604

    private void AddRecipes(DatabaseService databaseService, List<AmmoConfigRecipe> recipes, string newId)
    {
        foreach (var recipe in recipes)
        {
            try {
                databaseService.GetHideout().Production.Recipes.Add(CreateRecipe(recipe, newId));
            } catch (InvalidIdException iie) {
                Console.WriteLine($"[DRAX] Invalid recipe id for new ammo {newId}");
            } catch (InvalidRecipeException ire) {
                Console.WriteLine($"[DRAX] Invalid recipe {recipe.Id}: " + ire.Message);
            }
        }
    }
#pragma warning restore CS8602
}
