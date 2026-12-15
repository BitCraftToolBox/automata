import json
import os
import re
import uuid
from pathlib import Path

import requests
from dotenv import load_dotenv
from websockets import Subprotocol
from websockets.exceptions import WebSocketException
from websockets.sync.client import connect

uri = '{scheme}://{host}/v1/database/{module}/{endpoint}'
proto = Subprotocol('v1.json.spacetimedb')


def get_tables(host, module, table_names, auth):
    save_data = {}
    try:
        with connect(
                uri.format(scheme='wss', host=host, module=module, endpoint='subscribe'),
                # user_agent_header='BitCraftToolBox/automata',
                additional_headers={"Authorization": auth} if auth else {},
                subprotocols=[proto],
                max_size=None,
                max_queue=None
        ) as ws:
            # STDB sends an IdentityToken message first. Just read it out and ignore the contents.
            ws.recv()
            # one off queries only support one statement, so we only send one at a time, and put all the results in the dict
            for table_name in table_names:
                query = json.dumps(dict(OneOffQuery=dict(
                    # the message id will be returned to us so we can match query and response, but we don't actually care so just generate and forget
                    message_id=str(uuid.uuid4()).replace('-', ''),
                    query_string=f'SELECT * FROM {table_name};'
                )))
                ws.send(query)
                for msg in ws:
                    data = json.loads(msg)
                    if 'OneOffQueryResponse' in data:
                        if 'some' in data['OneOffQueryResponse']['error']:
                            raise ValueError(data['OneOffQueryResponse']['error']['some'])
                        table_data = data['OneOffQueryResponse']['tables']
                        # because we're only doing one table at once, this *should* be singular,
                        # but technically the spec allows for multiple
                        for table in table_data:
                            name = table['table_name']
                            rows = table['rows']
                            save_data[name] = [json.loads(row) for row in rows]
                        break
                    else:
                        print('Unexpected message returned: ' + data)
                        raise ValueError
    except WebSocketException as ex:
        raise ex

    return save_data


def table_names_to_file(schema, table_file):
    tables = schema.get("tables", [])
    tables = {t['name']: 'Public' in t['table_access'] for t in tables}
    public = [k for k, v in tables.items() if v]
    private = [k for k, v in tables.items() if not v]
    rls = schema.get("row_level_security", [])
    rls.sort(key=lambda x: x['sql'])
    with open(table_file, 'w') as f:
        json.dump(dict(public=public, private=private, row_level_security=rls), fp=f, indent=2)


def download_schema(host, module):
    target = uri.format(scheme='https', host=host, module=module, endpoint='schema')
    res = requests.get(target, params=dict(version=9))
    return res.json() if res.status_code == 200 else None


def get_schema(hostname, global_mod, region_mod):
    schema_glb = download_schema(hostname, global_mod)
    schema_reg = download_schema(hostname, region_mod)
    return schema_glb, schema_reg


# KEEP IN SYNC with the canonical TS definition in kit `packages/static-data/src/tables.ts`
# (`isStaticSchemaTable`, `STATIC_EXTRA_*`, `DEFAULT_SCAN_REGIONS`, `regionModules`). Changes there
# must be copied here and to the TS and C# scripts.
_desc_re = re.compile(r".+_desc(_v\d+)?$")
_extra_tables = ['claim_tile_cost']
_extra_views = ['compendium_resource_biomes']


def _is_static_table(tbl):
    if 'Public' not in tbl['table_access']:
        return False
    name = tbl['name']
    if _desc_re.match(name):
        return True
    if name.endswith('_state'):
        return False
    if name in _extra_tables:
        return True
    return False


def _static_views(schema):
    # Views live in `misc_exports` (not `tables`), but are subscribable/queryable like tables.
    return [
        v['name'] for e in schema.get('misc_exports', [])
        if (v := e.get('View')) and v.get('is_public') and v['name'] in _extra_views
    ]


def _row_key(row):
    # rows come back as either objects or positional arrays, depending on the table/view
    return tuple(row.values()) if isinstance(row, dict) else tuple(row)


def _region_modules(region_mod):
    """Names of all region modules, derived from the configured one (e.g. idc-2 -> idc-1, idc-7, ...)."""
    regions = [int(r) for r in (os.getenv('BITCRAFT_SCAN_REGIONS') or '7,8,9,12,13,14,17,18,19').split(',') if r.strip()]
    m = re.match(r'^(.*?)(\d+)$', region_mod)
    if not m:
        return [region_mod]
    return [f'{m.group(1)}{i}' for i in regions]


def get_aggregated_views(host, region_mod, view_names, auth):
    """
    Views hold per-region data (each region module decides what it wants to spawn), so the 'static' version
    is the set union of the rows across every region. Regions that don't exist or can't be queried are skipped.
    """
    result = {name: {} for name in view_names}
    if not view_names:
        return {}
    for module in _region_modules(region_mod):
        try:
            data = get_tables(host, module, view_names, auth)
        except (WebSocketException, ValueError, OSError) as ex:
            print(f'Skipping {module} for views: {ex}')
            continue
        for name in view_names:
            for row in data.get(name, []):
                # dedupe on canonical JSON, dicts aren't hashable
                result[name].setdefault(json.dumps(row, sort_keys=True), row)
        print(f'{module}: ' + ', '.join(f'{n}={len(data.get(n, []))}' for n in view_names))
    return {name: list(rows.values()) for name, rows in result.items()}


def save_tables(data_dir, tables, schema):
    schema_types = schema['typespace']['types']
    table_map = {o['name']: (o['primary_key'][0], o['product_type_ref']) for o in schema['tables'] if o['name'] in tables}

    for name, data in tables.items():
        if name in table_map:
            table_schema = table_map[name]
            pk_idx = table_schema[0]
            table_type_ref = table_schema[1]
            pk_name = schema_types[table_type_ref]["Product"]["elements"][pk_idx]["name"]["some"]
            data = sorted(data, key=lambda x: x[pk_name])
        else:
            # views have no primary key; sort on every column for a stable order
            data = sorted(data, key=_row_key)

        if name == 'building_function_type_mapping_desc':
            for row in data:
                row['desc_ids'] = sorted(row['desc_ids'])

        with open(data_dir / (name + '.json'), 'w') as f:
            json.dump(data, fp=f, indent=2)


def main():
    data_dir = Path(os.getenv('DATA_DIR') or 'workspace/data/sats-json')
    data_dir.mkdir(parents=True, exist_ok=True)
    stdb_host = os.getenv('BITCRAFT_SPACETIME_HOST')
    if not stdb_host:
        raise ValueError('BITCRAFT_SPACETIME_HOST not set')
    global_mod = os.getenv('BITCRAFT_GLOBAL_MODULE') or 'bitcraft-global'
    region_mod = os.getenv('BITCRAFT_REGION_MODULE') or 'bitcraft-2'
    auth = os.getenv('BITCRAFT_BEARER_TOKEN') or None
    auth = ('Bearer ' + auth) if auth else None

    schema_glb, schema_reg = get_schema(stdb_host, global_mod, region_mod)
    table_names_to_file(schema_glb, data_dir / 'global_tables.json')
    table_names_to_file(schema_reg, data_dir / 'region_tables.json')

    static_tables = [t['name'] for t in schema_glb.get("tables", []) if _is_static_table(t)]
    # views only exist on the region module
    static_views = [v for v in _static_views(schema_reg) if v not in static_tables]

    static_dir = data_dir / 'static'
    static_dir.mkdir(parents=True, exist_ok=True)

    # would like to get the static data from the global db, but it has a few empty tables
    # update 2026-02-24: still missing a bunch https://i.imgur.com/fGnZHqk.png
    static_data = get_tables(stdb_host, region_mod, static_tables, auth)
    # views are per-region, so they're aggregated over all the regions instead
    static_data.update(get_aggregated_views(stdb_host, region_mod, static_views, auth))
    save_tables(static_dir, static_data, schema_reg)


if __name__ == '__main__':
    load_dotenv('.env.local', verbose=False)
    main()

    if _gho := os.getenv('GITHUB_OUTPUT'):
        with open(_gho, 'a') as _gho_f:
            _gho_f.write(f'updated_data=true')
