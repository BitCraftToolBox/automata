using System.Reflection;
using System.Text.RegularExpressions;
using BitCraftRegion.Types;
using dotenv.net;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

DotEnv.Load(new DotEnvOptions(envFilePaths: ["../../.env.local", "../../../../../.env.local"]));

try
{
    await Main();
}
catch (Exception ex)
{
    Console.WriteLine(ex);
}

return;

async Task Main()
{
    // Get environment variables
    var host = Environment.GetEnvironmentVariable("BITCRAFT_SPACETIME_HOST");
    var region = Environment.GetEnvironmentVariable("BITCRAFT_REGION_MODULE") ?? "bitcraft-2";
    var token = Environment.GetEnvironmentVariable("BITCRAFT_BEARER_TOKEN");
    var dataDir = Environment.GetEnvironmentVariable("DATA_DIR") ?? "workspace/data/cereal-cs";
    Directory.CreateDirectory(dataDir);

    if (string.IsNullOrEmpty(host))
    {
        throw new Exception("Missing required environment variable BITCRAFT_SPACETIME_HOST.");
    }

    // Grab the global schema in the same run as the region one so the two can't drift apart.
    // Schema only: there's no static data in the global module that isn't in the region dump.
    var globalModule = Environment.GetEnvironmentVariable("BITCRAFT_GLOBAL_MODULE");
    if (string.IsNullOrEmpty(globalModule))
    {
        Console.WriteLine("BITCRAFT_GLOBAL_MODULE not set; skipping global_schema.json.");
    }
    else
    {
        var globalSchema = await DownloadSchema(host, globalModule);
        File.WriteAllText(Path.Combine(dataDir, "global_schema.json"), globalSchema.ToString(Formatting.Indented));
    }

    var (tables, views) = await GetStaticTableNames(host, region, dataDir);

    var staticDir = Path.Combine(dataDir, "static");
    Directory.CreateDirectory(staticDir);

    var applied = RunSubscription(host, region, token, tables.Keys.ToArray(), ctx =>
    {
        foreach (var (table, sortKey) in tables)
        {
            WriteTable(staticDir, table, ReadTable(ctx, table), sortKey);
        }
    });
    if (!applied)
    {
        throw new Exception($"Failed to read static tables from {region}.");
    }

    // Views hold per-region data, so they're aggregated (as a set) over all the scanned regions
    // instead of being read from the configured one.
    if (views.Length > 0)
    {
        var unique = views.ToDictionary(v => v, _ => new Dictionary<string, JToken>());
        foreach (var regionModule in RegionModules(region))
        {
            var counts = new List<string>();
            var ok = RunSubscription(host, regionModule, token, views, ctx =>
            {
                foreach (var view in views)
                {
                    var rows = ReadTable(ctx, view);
                    counts.Add($"{view}={rows.Count}");
                    foreach (var row in rows)
                    {
                        // dedupe on canonical JSON
                        unique[view][row.ToString(Formatting.None)] = row;
                    }
                }
            });
            Console.WriteLine(ok
                ? $"{regionModule}: {string.Join(", ", counts)}"
                : $"Skipping {regionModule} for views.");
        }

        foreach (var view in views)
        {
            // no primary key on views; sort on the serialized row for a stable order
            var sorted = unique[view].OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value);
            WriteTable(staticDir, view, new JArray(sorted), "");
        }
    }

    var gho = Environment.GetEnvironmentVariable("GITHUB_OUTPUT");
    if (!string.IsNullOrEmpty(gho)) {
        File.AppendAllText(gho, "updated_data=true");
    }
}

// Module names of the regions to scan for views, derived from the configured module (e.g. idc-2 -> idc-7, ...).
IEnumerable<string> RegionModules(string module)
{
    var m = Regex.Match(module, @"^(.*?)(\d+)$");
    if (!m.Success)
    {
        return [module];
    }

    var regions = (Environment.GetEnvironmentVariable("BITCRAFT_SCAN_REGIONS") is { Length: > 0 } env ? env : "7,8,9,12,13,14,17,18,19")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    return regions.Select(r => m.Groups[1].Value + r);
}

// Connects to a module, subscribes to the given tables and calls onApplied once the data is there.
// Returns false if the connection or subscription failed (or onApplied wasn't reached).
bool RunSubscription(string host, string module, string? bearerToken, string[] tables, Action<SubscriptionEventContext> onApplied)
{
    var cts = new CancellationTokenSource();
    var applied = false;
    var conn = DbConnection.Builder()
        .WithUri("https://" + host)
        .WithDatabaseName(module)
        .WithToken(bearerToken)
        .OnConnect((c, _, _) =>
        {
            c.SubscriptionBuilder()
                .OnApplied(ctx =>
                {
                    onApplied(ctx);
                    applied = true;
                    ctx.Disconnect();
                })
                .OnError((_, e) =>
                {
                    Console.WriteLine($"Subscription error for {module}: {e}");
                    cts.Cancel();
                })
                .Subscribe(tables.Select(t => $"SELECT * FROM {t};").ToArray());
        })
        .OnConnectError(e =>
        {
            OnConnectError(e);
            cts.Cancel();
        })
        .OnDisconnect((_, err) =>
        {
            OnDisconnected(err);
            cts.Cancel();
        })
        .Build();
    var thread = new Thread(() => ProcessThread(conn, cts.Token));
    thread.Start();
    thread.Join();
    return applied;
}

void ProcessThread(DbConnection conn, CancellationToken ct)
{
    try
    {
        while (!ct.IsCancellationRequested)
        {
            conn.FrameTick();
            Thread.Sleep(100);
        }
    }
    finally
    {
        conn.Disconnect();
    }
}

async Task<JObject> DownloadSchema(string host, string module)
{
    using var client = new HttpClient();
    var response = await client.GetAsync($"https://{host}/v1/database/{module}/schema?version=9");
    if (!response.IsSuccessStatusCode)
    {
        throw new Exception($"Failed to download schema for {module}: {response.StatusCode}");
    }

    var content = await response.Content.ReadAsStringAsync();
    var schema = JsonConvert.DeserializeObject<JObject>(content);
    if (schema == null || !schema.ContainsKey("tables"))
    {
        throw new Exception("Invalid schema format: 'tables' field not found");
    }

    // Sort row_level_security by sql to avoid spurious diffs
    if (schema.TryGetValue("row_level_security", out var rlsToken) && rlsToken is JArray rls)
    {
        var sorted = new JArray(rls.OrderBy(item => item["sql"]?.ToString()));
        schema["row_level_security"] = sorted;
    }

    return schema;
}

async Task<(Dictionary<string, string> tables, string[] views)> GetStaticTableNames(string host, string module, string dataDir)
{
    var schema = await DownloadSchema(host, module);
    var tableArray = schema["tables"]!;

    var schemaPath = Path.Combine(dataDir, "region_schema.json");
    File.WriteAllText(schemaPath, schema.ToString(Formatting.Indented));

    var schemaTypes =
        schema.TryGetValue("typespace", out var typespaceToken) && typespaceToken is JObject typespace 
            && typespace.TryGetValue("types", out var typesToken) && typesToken is JArray types
        ? types.ToObject<List<Dictionary<string, object>>>()
        : null;
    if (schemaTypes == null)
    {
        throw new Exception("Invalid schema format: typespace or types field not found or not in expected format.");
    }

    // Extract the types JArray for later use in GetPrimaryKey
    JArray? typesArray = null;
    if (schema.TryGetValue("typespace", out var typespaceTokenTemp) && typespaceTokenTemp is JObject typespaceTemp
        && typespaceTemp.TryGetValue("types", out var typesTokenTemp) && typesTokenTemp is JArray typesArrayTemp)
    {
        typesArray = typesArrayTemp;
    }

    var schemaTables = ((JArray) tableArray).ToObject<List<Dictionary<string, object>>>();
    if (schemaTables == null)
    {
        throw new Exception("Invalid schema format: tables wasn't a list of dictionaries.");
    }

    // KEEP IN SYNC with the canonical TS definition in kit `packages/static-data/src/tables.ts`
    // (`isStaticSchemaTable`, `STATIC_EXTRA_*`, `DEFAULT_SCAN_REGIONS`, `regionModules`). Changes there
    // must be copied here and to the TS and Python scripts.
    var descRegex = new Regex("_desc(_v\\d+)?$");
    var extraTables = new[] { "claim_tile_cost" };
    var tables = schemaTables
        .Where(t => ((JObject) t["table_access"]).ContainsKey("Public"))
        .Select(t => (string) t["name"])
        .Where(name => !string.IsNullOrEmpty(name))
        .Where(name => !name.EndsWith("_state"))
        .Where(name => descRegex.IsMatch(name) || Array.IndexOf(extraTables, name) > -1)
        .ToList();

    // Views are exported under `misc_exports` rather than `tables`, but subscribe like tables.
    // They're returned separately because they hold per-region data and get aggregated over all regions.
    var extraViews = new[] { "compendium_resource_biomes" };
    var views = new List<string>();
    if (schema.TryGetValue("misc_exports", out var miscToken) && miscToken is JArray miscExports)
    {
        views.AddRange(miscExports
            .Select(e => e["View"] as JObject)
            .Where(v => v != null && (bool?) v["is_public"] == true)
            .Select(v => (string) v!["name"]!)
            .Where(name => Array.IndexOf(extraViews, name) > -1));
    }
    
    // Build a map of table name to (primary_key_index, product_type_ref)
    var tableMap = new Dictionary<string, (int pkIdx, long typeRef)>();
    foreach (var table in tables)
    {
        var tableEntry = ((JArray) tableArray).FirstOrDefault(t => (string) t["name"]! == table);
        if (tableEntry == null) continue;
        var primaryKey = (int) tableEntry["primary_key"]![0]!;
        var productTypeRef = (long) tableEntry["product_type_ref"]!;
        tableMap[table] = (primaryKey, productTypeRef);
    }

    return (tables.ToDictionary(name => name, GetPrimaryKey), views.ToArray());

    string GetPrimaryKey(string tableName)
    {
        if (!tableMap.TryGetValue(tableName, out var tableInfo))
        {
            return "";
        }

        if (typesArray == null || tableInfo.typeRef < 0 || tableInfo.typeRef >= typesArray.Count)
        {
            return "";
        }

        if (typesArray[(int)tableInfo.typeRef] is not JObject typeObj || !typeObj.TryGetValue("Product", out var productToken) || productToken is not JObject product)
        {
            return "";
        }

        if (!product.TryGetValue("elements", out var elementsToken) || elementsToken is not JArray elements)
        {
            return "";
        }

        if (tableInfo.pkIdx < 0 || tableInfo.pkIdx >= elements.Count)
        {
            return "";
        }

        if (elements[tableInfo.pkIdx] is not JObject element || !element.TryGetValue("name", out var nameToken) || nameToken is not JObject nameObj)
        {
            return "";
        }

        if (nameObj.TryGetValue("some", out var nameValue))
        {
            return (string?) nameValue ?? "";
        }

        return "";
    }
}

MethodInfo ReflectTables(RemoteTables remoteTables)
{
    var methodInfo = remoteTables.GetType().BaseType?.GetMethod("GetTable",
        BindingFlags.NonPublic | BindingFlags.Instance,
        null, [typeof(string)], null);

    if (methodInfo == null)
    {
        throw new Exception("GetTable method not found in RemoteTablesBase");
    }

    return methodInfo;
}

MethodInfo ReflectIterator(object handle)
{
    var methodInfo = handle.GetType().BaseType?.GetMethod("Iter");

    if (methodInfo == null)
    {
        throw new Exception("Iter method not found in RemoteTableHandle");
    }

    return methodInfo;
}

JArray ReadTable(SubscriptionEventContext ctx, string table)
{
    var converters = new StringEnumConverter();
    var tblHandle = ReflectTables(ctx.Db).Invoke(ctx.Db, [table])!;
    var tblIter = ReflectIterator(tblHandle).Invoke(tblHandle, [])!;
    return JArray.FromObject(tblIter, JsonSerializer.CreateDefault(new JsonSerializerSettings { Converters = [converters] }));
}

void WriteTable(string dataDir, string table, JArray array, string sortKey)
{
    if (array.Count > 0)
    {
        if (!string.IsNullOrEmpty(sortKey))
        {
            var sorted = array.OrderBy(item => item[sortKey]?.ToObject<object>());
            array = new JArray(sorted);
        }

        if (table.Equals("building_function_type_mapping_desc"))
        {
            foreach (var obj in array)
            {
                obj["desc_ids"] = new JArray(obj["desc_ids"]!.OrderBy(id => id.ToObject<int>()));
            }
        }
    }

    File.WriteAllText($"{dataDir}/{table}.json", JsonConvert.SerializeObject(array, Formatting.Indented));
}

void OnConnectError(Exception e)
{
    Console.Write($"Error while connecting: {e}");
}

void OnDisconnected(Exception? e)
{
    Console.Write(e != null ? $"Disconnected abnormally: {e}" : "Disconnected normally.");
}
