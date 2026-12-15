import {DbConnection, REMOTE_MODULE} from './bindings/src'
import {AlgebraicType, BinaryWriter} from "spacetimedb";
import * as fs from "node:fs";
import {createHash} from "node:crypto";
import * as path from "node:path";

fs.existsSync('../../.env.local') && require('dotenv').config({path: '../../.env.local'});

const data_dir = process.env.DATA_DIR || "../../workspace/data/bsatn/static";

!fs.existsSync(data_dir) && fs.mkdirSync(data_dir, {recursive: true});

interface SchemaResponse {
    tables: [
        {
            name: string;
            table_access: Record<'Public' | 'Private', []>;
        }
    ];
    misc_exports?: { View?: { name: string; is_public: boolean } }[];
}

async function downloadSchema(host: string, module: string): Promise<SchemaResponse> {
    const response = await fetch(`https://${host}/v1/database/${module}/schema?version=9`);
    if (!response.ok) {
        throw new Error(`Failed to download schema for ${module}: ${response.statusText}`);
    }
    return await response.json();
}

// KEEP IN SYNC with the canonical definition in kit `packages/static-data/src/tables.ts`
// (`isStaticSchemaTable`, `STATIC_EXTRA_*`, `DEFAULT_SCAN_REGIONS`, `regionModules`). This script
// has no kit dependency, so changes there must be copied here and to the Python and C# scripts.
function isStaticTable(tbl: { name: string; table_access: Record<'Public' | 'Private', []> }): boolean {
    if (tbl.table_access['Private']) {
        return false;
    }
    const name = tbl.name;
    if (name.match(/_desc(_v\d+)?$/)) {
        return true;
    }
    if (name.endsWith('_state')) {
        return false;
    }
    const extraTables = ['claim_tile_cost'];
    return extraTables.includes(name);
}

type Rows = Map<string, any[]>;

// Connects to one module, subscribes, and resolves with the rows of every subscribed table (by camelCase accessor).
function fetchTables(host: string, module: string, subscriptions: string[], accessors: string[]): Promise<Rows> {
    return new Promise<Rows>((resolve, reject) => {
        let result: Rows | undefined;
        DbConnection.builder()
            .withUri('wss://' + host)
            .withDatabaseName(module)
            .withToken(process.env.BITCRAFT_BEARER_TOKEN)
            .onConnect((conn: DbConnection) => {
                conn.subscriptionBuilder().onApplied(() => {
                    result = new Map();
                    for (const accessor of accessors) {
                        const table: any = conn.db[accessor as keyof typeof conn.db];
                        result.set(accessor, Array.from(table.iter()));
                    }
                    conn.disconnect();
                }).onError((ctx: any) => {
                    reject(ctx.event ?? new Error(`Subscription failed for ${module}`));
                    conn.disconnect();
                }).subscribe(subscriptions);
            })
            .onConnectError((_, err) => reject(err))
            .onDisconnect(() => {
                result ? resolve(result) : reject(new Error(`Disconnected from ${module} before data was received`));
            })
            .build();
    });
}

// Module names of the regions to scan for views, derived from the configured module (e.g. idc-2 -> idc-7, ...).
function regionModules(module: string): string[] {
    const m = module.match(/^(.*?)(\d+)$/);
    if (!m) {
        return [module];
    }
    const regions = (process.env.BITCRAFT_SCAN_REGIONS || '7,8,9,12,13,14,17,18,19')
        .split(',').map(r => r.trim()).filter(r => r !== '');
    return regions.map(r => `${m[1]}${r}`);
}

interface ManifestTable {
    name: string;
    rows: number;
    sha256: string;
}

/**
 * `manifest.json`, written next to `static/`: a version tag (`YYYY-MM-DD`, or `YYYY-MM-DD-N` for the
 * Nth change on one day), when it was generated, and every table file with its row count and hash.
 * Consumers read it instead of parsing commit messages, and can compare hashes to detect updates.
 */
interface Manifest {
    tag: string;
    generatedAt: string;
    tables: ManifestTable[];
}

/** Writes the manifest unless the tables are unchanged since the last one, so an idle run commits nothing. */
function writeManifest(manifestPath: string, tables: ManifestTable[]) {
    tables.sort((a, b) => a.name < b.name ? -1 : a.name > b.name ? 1 : 0);
    let previous: Manifest | undefined;
    try {
        previous = JSON.parse(fs.readFileSync(manifestPath, 'utf8'));
    } catch {
        previous = undefined;
    }
    if (previous && JSON.stringify(previous.tables) === JSON.stringify(tables)) {
        console.log(`Manifest unchanged (${previous.tag})`);
        return;
    }
    const now = new Date();
    const date = now.toISOString().slice(0, 10);
    let tag = date;
    const m = previous?.tag.match(/^(\d{4}-\d{2}-\d{2})(?:-(\d+))?$/);
    if (m && m[1] === date) {
        tag = `${date}-${Number(m[2] ?? 1) + 1}`;
    }
    const manifest: Manifest = {tag, generatedAt: now.toISOString(), tables};
    fs.writeFileSync(manifestPath, JSON.stringify(manifest, null, 2) + '\n');
    console.log(`Wrote manifest ${tag}`);
}

const toHex = (bytes: Uint8Array) => Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');

async function main() {
    const host = process.env.BITCRAFT_SPACETIME_HOST;
    if (!host) {
        throw new Error('BITCRAFT_SPACETIME_HOST is not set');
    }
    let module = process.env.BITCRAFT_REGION_MODULE || 'bitcraft-2';
    const schema: SchemaResponse = await downloadSchema(host, module);

    const moduleTables = Object.values(REMOTE_MODULE.tables);
    const lookup = (name: string) => {
        const table = moduleTables.find(t => t.sourceName === name);
        if (!table) {
            throw new Error(`Table ${name} not found in generated bindings`);
        }
        return table;
    };

    const staticNames = schema.tables.filter(isStaticTable).map(t => t.name);
    // Views are exported under `misc_exports` rather than `tables`, but subscribe like tables.
    // They hold per-region data, so they are aggregated over all regions instead of read from this module.
    const extraViews = ['compendium_resource_biomes'];
    const viewNames = (schema.misc_exports ?? [])
        .filter(e => e.View?.is_public && extraViews.includes(e.View.name))
        .map(e => e.View!.name);

    const manifestTables: ManifestTable[] = [];
    const write = (snake: string, rows: any[], rowType: any) => {
        const bw = new BinaryWriter(1024 * 1024);
        AlgebraicType.makeSerializer(AlgebraicType.Array(AlgebraicType.Product(rowType)))(bw, rows);
        const bytes = bw.getBuffer();
        // this is the one place we could probably write async and await on all the files at the end,
        // but that seems like too much effort for something already quite fast
        fs.writeFileSync(`${data_dir}/${snake}.bsatn`, bytes);
        manifestTables.push({name: snake, rows: rows.length, sha256: createHash('sha256').update(bytes).digest('hex')});
    };

    const tables = staticNames.map(lookup);
    const staticRows = await fetchTables(host, module,
        tables.map(t => `SELECT * FROM ${t.sourceName};`), tables.map(t => t.accessorName));
    for (const table of tables) {
        let array = staticRows.get(table.accessorName)!;
        if (table.sourceName === 'building_function_type_mapping_desc') {
            array = array.map((o: any) => {
                o['descIds'] = o['descIds'].sort((a: number, b: number) => a - b);
                return o;
            });
        }
        // No sort here: native table order is semantically relevant and is stable in
        // practice (verified across separate runs), so we leave it as delivered.
        write(table.sourceName, array, table.rowType);
    }

    if (viewNames.length > 0) {
        const views = viewNames.map(lookup);
        const unique = new Map<string, Map<string, any>>(views.map(v => [v.sourceName, new Map()]));
        for (const regionModule of regionModules(module)) {
            let rows: Rows;
            try {
                rows = await fetchTables(host, regionModule,
                    views.map(v => `SELECT * FROM ${v.sourceName};`), views.map(v => v.accessorName));
            } catch (err) {
                console.warn(`Skipping ${regionModule} for views:`, err);
                continue;
            }
            const counts: string[] = [];
            for (const view of views) {
                const viewRows = rows.get(view.accessorName)!;
                counts.push(`${view.sourceName}=${viewRows.length}`);
                const serialize = AlgebraicType.makeSerializer(AlgebraicType.Product(view.rowType));
                for (const row of viewRows) {
                    // dedupe on the serialized row
                    const bw = new BinaryWriter(256);
                    serialize(bw, row);
                    unique.get(view.sourceName)!.set(toHex(bw.getBuffer()), row);
                }
            }
            console.log(`${regionModule}: ${counts.join(', ')}`);
        }
        for (const view of views) {
            // no primary key on views; sort on the serialized row for a stable order
            const sorted = [...unique.get(view.sourceName)!.entries()]
                .sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0)
                .map(([, row]) => row);
            write(view.sourceName, sorted, view.rowType);
        }
    }

    console.log("Wrote bins");
    writeManifest(path.join(data_dir, '..', 'manifest.json'), manifestTables);
    const gho = process.env.GITHUB_OUTPUT;
    if (gho) {
        fs.appendFileSync(gho, "updated_data=true\n");
    }
}

main().then(() => {
    process.exit(0);
}).catch(error => {
    console.error('Error:', error);
    process.exit(1);
});
