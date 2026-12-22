# The Unofficial PostgreSQL adapter for Jellyfin Server

This plugin lets [Jellyfin Server](https://github.com/jellyfin/jellyfin) keep its library in PostgreSQL instead of SQLite.

> [!IMPORTANT]
> This plugin is __HIGHLY__ experimental and takes several extra steps to set up.
>
> It is __NOT__ meant for a production Jellyfin server. It is for advanced users who want to experiment and find the problems we will face once the Jellyfin server supports PostgreSQL by default.
>
> Issues __MAY__ not be fixed.
>
> # !!!Use at your own risk!!!
> Full explanation here: https://github.com/JPVenson/Jellyfin.Pgsql/issues/27

**This version is for Jellyfin 12.4 only.** Don't update Jellyfin until there is a version of the plugin for the next release.

**Don't switch for speed.** In our benchmark, SQLite was faster with one and with five people clicking around non-stop. From ten to forty, neither was clearly ahead, and a library with about 14,000 episodes didn't change that. For one person you would hardly notice: the home screen took 60 ms with PostgreSQL and 32 ms with SQLite. The test ran on a 10-core Mac with PostgreSQL in Docker.

- [What this fork adds](#what-this-fork-adds)
- [Set up](#set-up)
- [Move an existing server from SQLite](#move-an-existing-server-from-sqlite)
- [Without Docker](#without-docker)
- [Settings](#settings)
- [Good to know](#good-to-know)
- [Development](#development)

## What this fork adds

This is a fork of [JPVenson/Jellyfin.Pgsql](https://github.com/JPVenson/Jellyfin.Pgsql). It builds on the Jellyfin 12.4 support in [pull request 50](https://github.com/JPVenson/Jellyfin.Pgsql/pull/50) and adds five fixes, each also on a [branch of its own](../../branches):

- **No lost metadata when several libraries are scanned at once.** Jellyfin now writes one transaction at a time, as it does with SQLite. Before, two scans could add the same genre, tag or person at the same moment, and one item was saved without them.
- **No failed sign-ins from apps with a long version number.** Text columns have no length limit, as in SQLite.
- **A limit on connections**, `POSTGRES_MAX_POOL_SIZE`, so that a busy server can't use up PostgreSQL's memory.
- **A working load file** for moving from SQLite. It copies every row and continues the id counters.
- **A complete plugin zip** from the Build Plugin workflow. It used to lack the Npgsql libraries that the plugin needs.

## Set up

Run all commands in the folder with your `docker-compose.yaml`.

### 1. Build the image

There is no published image for Jellyfin 12.4 yet, so build it from this repository:

```bash
git clone https://github.com/adam-the/Jellyfin.Pgsql.git
docker build -t jellyfin-pgsql:12.4 -f Jellyfin.Pgsql/docker/Dockerfile Jellyfin.Pgsql
```

### 2. Save the connection settings

This creates `postgres.env` with a random password. PostgreSQL, Jellyfin and the migration all read it.

```bash
cat > postgres.env <<EOF
POSTGRES_HOST=postgres
POSTGRES_PORT=5432
POSTGRES_DB=jellyfin
POSTGRES_USER=jellyfin
POSTGRES_PASSWORD=$(openssl rand -hex 24)
POSTGRES_MAX_POOL_SIZE=10
EOF
chmod 600 postgres.env
```

### 3. Change `docker-compose.yaml`

Add the `postgres` service and the `networks` part. In your `jellyfin` service, change `image` and add `env_file` and `depends_on`. Keep the rest of it as it is.

```yaml
services:
  jellyfin:
    image: jellyfin-pgsql:12.4
    env_file: postgres.env
    depends_on:
      postgres:
        condition: service_healthy
    ports:
      - 8096:8096
    volumes:
      - /path/to/config:/config
      - /path/to/cache:/cache
      - /path/to/media:/media
    restart: unless-stopped

  postgres:
    image: postgres:18
    command: postgres -c jit=off            # with JIT, Jellyfin's queries take several times the memory
    env_file: postgres.env
    environment:
      POSTGRES_INITDB_ARGS: --lc-collate=C  # sort text the way SQLite does
    healthcheck:
      test: pg_isready -h 127.0.0.1 -U jellyfin
      interval: 5s
      retries: 20
    volumes:
      - /path/to/postgres:/var/lib/postgresql
    restart: unless-stopped

networks:
  default:
    name: jellyfin
```

**New server?** Run `docker compose up -d` and open http://localhost:8096.

**Moving an existing server?** Don't start it yet. Go on with the next section.

## Move an existing server from SQLite

Your SQLite database is copied, never changed, so you can [go back](#go-back-to-sqlite). Your server is only down from step 2 to step 5.

Before you start:

- **Update your server to Jellyfin 12.4 while it still uses SQLite, and start it once.** That start updates the SQLite database to the tables this version expects.
- Back up your config folder.
- Do the three steps under [Set up](#set-up), but don't start Jellyfin on PostgreSQL.

### 1. Let an empty Jellyfin create the tables

```bash
docker compose up -d --wait postgres
docker run -d --name jellyfin-empty --network jellyfin --env-file postgres.env jellyfin-pgsql:12.4
until docker logs jellyfin-empty 2>&1 | grep -q "Startup complete"; do sleep 1; done
docker stop jellyfin-empty && docker rm -v jellyfin-empty
```

This normally takes less than a minute. If it doesn't finish, press Ctrl+C and look at `docker logs jellyfin-empty`.

Don't use your own config folder here. Jellyfin only creates the tables for a server that has never been set up. Otherwise it stops with the message `This server has been set up before`.

Then count the indexes and foreign keys, and note both numbers for step 4:

```bash
docker compose exec -T postgres psql -U jellyfin -c "select (select count(*) from pg_indexes where schemaname = 'public') as indexes, (select count(*) from pg_constraint where contype = 'f') as foreign_keys"
```

### 2. Stop your server and copy its database

```bash
docker compose stop jellyfin
mkdir sqlite-copy
cp /path/to/config/data/jellyfin.db* sqlite-copy/
```

The `*` matters: the latest changes can still be in `jellyfin.db-wal`. If the config folder belongs to another user, put `sudo` in front of commands that use it.

### 3. Load the copy into PostgreSQL

[`docker/jellyfindb.load`](docker/jellyfindb.load) tells [pgloader](https://pgloader.readthedocs.io) what to copy. It reads the connection from `postgres.env`, so there is nothing to edit.

```bash
docker run --rm --network jellyfin --env-file postgres.env \
  -v "$PWD/sqlite-copy:/config/data" \
  -v "$PWD/Jellyfin.Pgsql/docker/jellyfindb.load:/jellyfindb.load:ro" \
  postgres:18 bash -c "apt-get update -qq && apt-get install -y -qq pgloader > /dev/null 2>&1 && pgloader /jellyfindb.load"
```

pgloader first prints a few hundred warnings about column types and missing constraints. They are normal. What counts is the table at the end.

### 4. Check the copy

- In the table at the end of pgloader's output, the `errors` column must be 0 on every line.
- Count the indexes and foreign keys again with the command from step 1. The numbers must be the same. pgloader removes them while it loads and puts them back at the end. Without them, Jellyfin works but gets very slow.

Then let PostgreSQL take stock of its new tables, so that it plans queries well from the start:

```bash
docker compose exec -T postgres psql -U jellyfin -c "vacuum analyze"
```

Something wrong? `docker compose start jellyfin` starts your old server again, and nothing has changed for it. To retry, delete `sqlite-copy` and repeat steps 2 to 4. The load empties the tables first.

### 5. Start your server on PostgreSQL

Move the old database setting out of the way first. The image writes a new one, but refuses to start if it finds one for SQLite.

```bash
mv /path/to/config/config/database.xml /path/to/config/config/database.xml.sqlite
docker compose up -d
```

Sign in and check your libraries, your watched marks and playback. This shows that Jellyfin really uses PostgreSQL:

```bash
docker compose logs jellyfin | grep "PostgreSQL connection string"
```

Keep `sqlite-copy` until you are sure you want to stay.

### Go back to SQLite

```bash
docker compose stop jellyfin
mv /path/to/config/config/database.xml.sqlite /path/to/config/config/database.xml
rm -r /path/to/config/plugins/PostgreSQL
```

Change `image` back to `jellyfin/jellyfin:12.4` in `docker-compose.yaml` and run `docker compose up -d`. Whatever happened after the switch, such as new watched marks, is only in PostgreSQL.

## Without Docker

These are the same steps for the Debian and Ubuntu packages, with PostgreSQL on the same machine. On other systems the folders differ. The notes above apply here too.

<details>
<summary>Show the steps</summary>

Run all commands in a clone of this repository.

**1. Get the plugin.** Build it with the .NET 10 SDK:

```bash
dotnet publish Jellyfin.Plugin.Pgsql -c Release -o plugin
```

Or download `build-artifact` from a Build Plugin run of the last 30 days on the [Actions page](../../actions). Unzip it, then unzip the file inside it into a folder called `plugin`.

**2. Create the login and the database.**

```bash
cat > postgres.env <<EOF
POSTGRES_HOST=127.0.0.1
POSTGRES_PORT=5432
POSTGRES_DB=jellyfin
POSTGRES_USER=jellyfin
POSTGRES_PASSWORD=$(openssl rand -hex 24)
POSTGRES_MAX_POOL_SIZE=10
EOF
chmod 600 postgres.env
. ./postgres.env
sudo -u postgres psql <<EOF
CREATE ROLE jellyfin LOGIN PASSWORD '$POSTGRES_PASSWORD';
ALTER ROLE jellyfin SET jit = off;
CREATE DATABASE jellyfin OWNER jellyfin TEMPLATE template0 ENCODING 'UTF8' LC_COLLATE 'C';
EOF
```

**3. Let an empty Jellyfin create the tables.** Press Ctrl+C when it says `Startup complete`.

```bash
sudo systemctl stop jellyfin
mkdir -p empty/config empty/plugins/PostgreSQL
cp docker/database.xml empty/config/
cp plugin/*.dll empty/plugins/PostgreSQL/
(set -a; . ./postgres.env; jellyfin --datadir empty --configdir empty/config --cachedir empty/cache --logdir empty/log \
  --webdir /usr/share/jellyfin/web --ffmpeg /usr/lib/jellyfin-ffmpeg/ffmpeg)
```

Count the indexes and foreign keys, and note both numbers:

```bash
sudo -u postgres psql -d jellyfin -c "select (select count(*) from pg_indexes where schemaname = 'public') as indexes, (select count(*) from pg_constraint where contype = 'f') as foreign_keys"
```

**4. Copy the SQLite database and load it.**

```bash
sudo apt-get install -y pgloader
mkdir sqlite-copy
sudo cp /var/lib/jellyfin/data/jellyfin.db* sqlite-copy/
sudo chown "$USER" sqlite-copy/*
sed "s#/config/data/#$PWD/sqlite-copy/#" docker/jellyfindb.load > sqlite-copy/jellyfindb.load
(set -a; . ./postgres.env; pgloader sqlite-copy/jellyfindb.load)
sudo -u postgres psql -d jellyfin -c "vacuum analyze"
```

Ignore pgloader's many warnings, but check that the `errors` column of its table is 0 on every line and that the count from step 3 gives the same numbers.

**5. Start your server on PostgreSQL.**

```bash
sudo mkdir -p /var/lib/jellyfin/plugins/PostgreSQL /etc/systemd/system/jellyfin.service.d
sudo cp plugin/*.dll /var/lib/jellyfin/plugins/PostgreSQL/
sudo chown -R jellyfin:jellyfin /var/lib/jellyfin/plugins/PostgreSQL
sudo mv /etc/jellyfin/database.xml /etc/jellyfin/database.xml.sqlite
sudo install -o jellyfin -g jellyfin -m 644 docker/database.xml /etc/jellyfin/
sudo install -m 600 postgres.env /etc/jellyfin/
sudo tee /etc/systemd/system/jellyfin.service.d/postgres.conf <<EOF
[Unit]
After=postgresql.service

[Service]
EnvironmentFile=/etc/jellyfin/postgres.env
EOF
sudo systemctl daemon-reload
sudo systemctl start jellyfin
```

**Go back to SQLite:**

```bash
sudo systemctl stop jellyfin
sudo mv /etc/jellyfin/database.xml.sqlite /etc/jellyfin/database.xml
sudo rm -r /var/lib/jellyfin/plugins/PostgreSQL
sudo systemctl start jellyfin
```

Before an update of its tables, Jellyfin makes a backup with `pg_dump` and restores it with `psql` if the update fails. If PostgreSQL runs on another machine, install both here, in the server's version or newer.

</details>

## Settings

The plugin reads these environment variables:

| Variable | Default | |
|---|---|---|
| `POSTGRES_HOST` | `jellyfin` | Address of the PostgreSQL server. The Docker image doesn't start without it. |
| `POSTGRES_PORT` | `5432` | |
| `POSTGRES_DB` | `jellyfin` | |
| `POSTGRES_USER` | `jellyfin` | |
| `POSTGRES_PASSWORD` | | Required. |
| `POSTGRES_COMMAND_TIMEOUT` | `30` | Seconds before a query is cancelled, `0` for no limit. Raise it if a large library runs into timeouts. |
| `POSTGRES_MAX_POOL_SIZE` | `100` | Most connections at once. Further queries wait for a free one. Each connection can hold tens of MB of PostgreSQL's memory, so lower it on a small server. |

To use a PostgreSQL server you already have, leave the `postgres` service out of `docker-compose.yaml`, put your server's address in `postgres.env`, and create the login and database as in step 2 [without Docker](#without-docker).

## Good to know

- **Back up the database too.** A copy of the config folder no longer contains your library. This writes a backup to `jellyfin.dump`:

  ```bash
  docker compose exec -T postgres pg_dump -U jellyfin -Fc jellyfin > jellyfin.dump
  ```

- **Some items sort differently.** Items without a value come last where SQLite puts them first, and the other way round. You notice it when you sort by parental rating, date played or play count. When you sort by release date, items that only have a year all come before the others, not in the order of their years.
- **Jellyfin can't start without PostgreSQL.** It stops at once if PostgreSQL isn't ready. With `restart: unless-stopped`, Docker keeps starting it until PostgreSQL is.
- **You can't require TLS yet.** Jellyfin uses TLS if the PostgreSQL server offers it, but also connects without it. `POSTGRES_SSLMODE` and `POSTGRES_TRUSTSERVERCERTIFICATE`, which this page used to list, have no effect. Keep PostgreSQL on the same machine or on a network you trust.
- **Already on PostgreSQL with Jellyfin 12.1?** The update to 12.4 fails if your library has parental ratings. It needs a [server change](https://github.com/jellyfin/jellyfin/pull/18612) that Jellyfin 12.4 doesn't include.

## Development

Building needs the .NET 10 SDK:

```bash
dotnet build
```

To try the plugin, copy the DLLs from the build output into `plugins/PostgreSQL` in Jellyfin's data folder and [`docker/database.xml`](docker/database.xml) into its config folder. `PluginAssembly` in `database.xml` can also point straight to the build output, for example `../../../Jellyfin.Plugin.Pgsql/bin/Debug/net10.0/Jellyfin.Plugin.Pgsql.dll`. The VS Code setup in this repository runs Jellyfin from source and needs the `jellyfin` submodule.

### Add a migration

Jellyfin's tables can change with every version. This creates the matching migration for PostgreSQL:

```bash
dotnet tool restore
dotnet ef migrations add NAME --project Jellyfin.Plugin.Pgsql -- --migration-provider Jellyfin-PgSql
```

### Release

1. Set the new Jellyfin version in `Jellyfin.Plugin.Pgsql.csproj`, `build.yaml` and `docker/Dockerfile`, and at the top of this page.
2. Add a migration.
3. Publish a GitHub release. The workflows then attach the plugin zip to it and, in JPVenson's repository, publish the Docker image.
