#!/usr/bin/env node
// Convert the shipped legacy Compose contract, not arbitrary custom Compose files.
// Never run containers, modify the source configuration or generate replacement keys.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const schema = JSON.parse(fs.readFileSync(path.join(root, 'deploy/appsettings.schema.json'), 'utf8'));
class MigrationError extends Error {}
const fail = message => { throw new MigrationError(message); };
const object = () => Object.create(null);
const namePattern = /^[a-z][a-z0-9]*(?:[-_][a-z0-9]+)*$/;
const services = ['CacheConfig', 'RateLimiter', 'SecurityPolicySync', 'OutboundDeliverySync', 'SqlConcurrency'];
const requiredSecrets = ['McpKeySettings__HmacSecretKey', 'JwtSettings__SecretKey',
  'SecretProtection__DmlFingerprintKey'];

function renderLegacy(profile, directory, envFile, image) {
  const template = path.join(root, profile === 'distributed'
    ? 'docker-compose.distributed.legacy.yml' : 'docker-compose.legacy.yml');
  const result = spawnSync('docker', ['compose', '--project-directory', directory, '--env-file',
    envFile, '-f', template, 'config', '--format', 'json'], {
    env: { ...process.env, HSSQLAGENT_IMAGE: image }, encoding: 'utf8', maxBuffer: 8 * 1024 * 1024
  });
  // Compose stderr may contain interpolated values. Never forward it.
  if (result.error || result.status !== 0 || result.stderr.trim())
    fail('Legacy Compose rendering failed or reported warnings; check the env file and required settings privately.');
  try { return JSON.parse(result.stdout); }
  catch { fail('Legacy Compose did not produce valid JSON.'); }
}

function shapeAt(parts) {
  let shape = schema;
  for (const part of parts) {
    if (shape.$ref) shape = schema.definitions[shape.$ref.split('/').at(-1)];
    if (shape.oneOf) shape = shape.oneOf.find(item => item.type === 'array');
    shape = shape.type === 'array' && /^\d+$/.test(part) ? shape.items
      : shape.properties?.[part] ?? (typeof shape.additionalProperties === 'object' ? shape.additionalProperties : undefined);
    if (!shape) fail('Legacy configuration contains an unsupported setting; migrate custom configuration manually.');
  }
  if (shape.$ref) shape = schema.definitions[shape.$ref.split('/').at(-1)];
  return shape;
}

function put(target, parts, value) {
  let current = target;
  for (let i = 0; i < parts.length - 1; i++) {
    const key = parts[i];
    current[key] ??= /^\d+$/.test(parts[i + 1]) ? [] : object();
    current = current[key];
  }
  current[parts.at(-1)] = value;
}

function scalar(shape, value, setting) {
  if (shape.type === 'boolean') {
    if (!/^(true|false)$/i.test(value)) fail('Invalid boolean setting: ' + setting);
    return value.toLowerCase() === 'true';
  }
  if (shape.type === 'integer') {
    if (!/^-?\d+$/.test(value) || !Number.isSafeInteger(Number(value)) ||
        Number(value) < -2147483648 || Number(value) > 2147483647)
      fail('Invalid integer setting: ' + setting);
    return Number(value);
  }
  if (shape.type !== 'string') fail('Unsupported legacy setting shape.');
  return value;
}

function addSecret(secrets, key, value) {
  if (!/^[A-Za-z0-9_.-]+$/.test(key) || Buffer.byteLength(key) > 255 ||
      key.startsWith('.') || /[\0\r\n]/.test(value))
    fail('A legacy secret cannot be represented losslessly as a mounted configuration file.');
  secrets.set(key, value);
}

function convert(environment) {
  const config = object();
  const secrets = new Map();
  const connections = object();
  config.$schema = './appsettings.schema.json';

  for (const [key, input] of Object.entries(environment)) {
    if (input == null) fail('A legacy environment setting has no resolved value.');
    const value = String(input);
    const parts = key.split('__');
    if (key === 'ASPNETCORE_URLS') {
      if (value !== 'http://+:8080' && value !== 'http://0.0.0.0:8080')
        fail('Custom legacy HTTP listeners require manual migration.');
      config.urls = value;
      continue;
    }
    const shape = shapeAt(parts);
    // Connection strings, driver-specific extra settings and webhook URLs may
    // contain credentials in arbitrary syntax, even when not named Password.
    const sensitive = shape.writeOnly || parts.at(-1) === 'ConnectionString' ||
      parts.at(-1) === 'ExtraSettings' ||
      (parts[0] === 'DmlApproval' && ['Endpoint', 'CallbackUrl'].includes(parts.at(-1))) ||
      (parts[0] === 'Operability' && ['AlertWebhookUrl', 'SiemWebhookUrl'].includes(parts.at(-1)));
    if (sensitive && value.length) addSecret(secrets, key, value);
    else put(config, parts, scalar(shape, value, key));
  }
  config.urls ??= 'http://+:8080';

  // Preserve the complete driver string; never split, normalize or guess at
  // passwords, aliases, TLS, escape syntax or other driver options.
  const admin = config.AdminDatabase;
  if (!admin || !['sqlite', 'postgres'].includes(admin.Provider?.toLowerCase()))
    fail('Unsupported legacy Admin Store provider.');
  const adminString = secrets.get('AdminDatabase__ConnectionString');
  if (!adminString) fail('Legacy Admin Store connection string is required.');
  connections.admin = { Provider: admin.Provider };
  addSecret(secrets, 'Connections__admin__ConnectionString', adminString);
  secrets.delete('AdminDatabase__ConnectionString');
  config.AdminDatabase = { Connection: 'admin' };

  // The legacy Compose mapping explicitly supplies every connection string.
  // Do not invent fallback for an explicitly empty Redis setting or enable an
  // approval store that the old deployment did not configure.
  const redis = new Map();
  for (const section of services) {
    const options = config[section];
    if (!options) fail('Missing legacy capability configuration.');
    if (options.Provider?.toLowerCase() !== 'redis') continue;
    const key = section + '__ConnectionString';
    const value = secrets.get(key);
    if (!value) fail('Missing Redis connection string for ' + section + '.');
    if (!redis.has(value)) {
      const name = 'redis-' + (redis.size + 1);
      redis.set(value, name);
      connections[name] = { Provider: 'Redis' };
      addSecret(secrets, 'Connections__' + name + '__ConnectionString', value);
    }
    options.Connection = redis.get(value);
    delete options.Provider;
    delete options.ConnectionString;
    secrets.delete(key);
  }
  config.Connections = connections;
  if (config.RateLimiting) {
    Object.assign(config.RateLimiter, config.RateLimiting);
    delete config.RateLimiting;
  }

  convertBootstrap(config, secrets);
  validateSecrets(config, secrets);
  return { config, secrets };
}

function convertBootstrap(config, secrets) {
  const databases = config.Bootstrap?.Databases;
  if (!Array.isArray(databases)) return;
  // The shipped legacy contract declares one database/key. Preserve indexed
  // configuration if the persisted identifier or literal CSV cannot be
  // represented exactly in the new shape. Never rename resource IDs.
  const validName = name => typeof name === 'string' && name.length <= 100 && namePattern.test(name);
  if (databases.some(db => !validName(db.BootstrapId) ||
      db.McpKeys.some(key => !validName(key.BootstrapId) ||
        (key.AllowedTools && key.AllowedTools.split(',').some(tool => !tool || tool.trim() !== tool)))))
    return;
  const named = object();
  function moveSecret(oldPrefix, newPrefix) {
    for (const [key, value] of [...secrets]) {
      if (!key.startsWith(oldPrefix + '__')) continue;
      addSecret(secrets, newPrefix + key.slice(oldPrefix.length), value);
      secrets.delete(key);
    }
  }
  for (const [index, db] of databases.entries()) {
    const id = db.BootstrapId;
    const oldPrefix = 'Bootstrap__Databases__' + index;
    const newPrefix = 'Bootstrap__Databases__' + id;
    const keys = object();
    for (const [keyIndex, key] of db.McpKeys.entries()) {
      const keyId = key.BootstrapId;
      const { BootstrapId, AllowedTools, ...fields } = key;
      if (AllowedTools) fields.AllowedTools = AllowedTools.split(',');
      keys[keyId] = fields;
      moveSecret(oldPrefix + '__McpKeys__' + keyIndex, newPrefix + '__McpKeys__' + keyId);
    }
    const { BootstrapId, McpKeys, ...fields } = db;
    named[id] = { ...fields, McpKeys: keys };
    moveSecret(oldPrefix, newPrefix);
  }
  config.Bootstrap.Databases = named;
}

function validateSecrets(config, secrets) {
  const dbId = config.SecretProtection?.DatabasePasswords?.ActiveKeyId;
  const dmlId = config.SecretProtection?.DmlPayloads?.ActiveKeyId;
  if (![dbId, dmlId].every(id => typeof id === 'string' && /^[A-Za-z0-9_-]{1,64}$/.test(id) && !id.includes('__')))
    fail('Legacy active key IDs are missing or unsupported.');
  const encryption = [
    'SecretProtection__DatabasePasswords__Keys__' + dbId,
    'SecretProtection__DmlPayloads__Keys__' + dmlId,
    requiredSecrets[2]
  ].map(key => secrets.get(key));
  if (encryption.some(value => !value || !/^[A-Za-z0-9+/]{43}=$/.test(value) ||
      Buffer.from(value, 'base64').toString('base64') !== value) || new Set(encryption).size !== 3)
    fail('Legacy encryption/fingerprint keys are missing, invalid or reused. Restore the original keys.');
  for (const key of requiredSecrets.slice(0, 2)) {
    const value = secrets.get(key);
    if (!value || Buffer.byteLength(value) < 32 ||
        value === 'YourMcpHmacSecretKeyHere-AtLeast32Bytes!' || value === 'YourSuperSecretKeyHere-AtLeast32Bytes!')
      fail('Legacy signing key is missing or a sample placeholder: ' + key);
  }
}

// Escape Compose interpolation in generated literal strings; secret contents
// are never serialized into the Compose document.
const literal = value => String(value).replaceAll(';
const bind = (source, target, readOnly = false) => ({
  type: 'bind', source: literal(source), target, read_only: readOnly, bind: { create_host_path: false }
});

function composeFor(profile, directory, rendered, image) {
  const data = path.join(directory, 'data');
  const original = rendered.services?.['hs-sql-agent'];
  if (!original?.volumes?.some(volume => volume.type === 'bind' && volume.source === data && volume.target === '/app/data'))
    fail('Unexpected legacy data mount; migrate custom storage manually.');
  const app = {
    image, ports: ['127.0.0.1:8080:8080'],
    volumes: [bind('./appsettings.json', '/app/appsettings.json', true),
      bind('./secrets', '/run/secrets', true), bind(data, '/app/data')],
    stop_grace_period: '60s', restart: 'unless-stopped',
    healthcheck: { test: ['CMD', 'curl', '--fail', '--silent', '--max-time', '3', 'http://127.0.0.1:8080/health/ready'],
      interval: '5s', timeout: '4s', retries: 24, start_period: '20s' }
  };
  const result = { name: 'hs-sql-agent-migrated', services: { 'hs-sql-agent': app } };
  if (profile === 'standalone') return { result };
  const postgres = rendered.services.postgres;
  const pg = postgres?.environment;
  if (!pg?.POSTGRES_DB || !pg.POSTGRES_USER || !pg.POSTGRES_PASSWORD || /[\0\r\n]/.test(pg.POSTGRES_PASSWORD) ||
      !postgres.volumes?.some(volume => volume.type === 'bind' && volume.source === path.join(data, 'postgres') &&
        volume.target === '/var/lib/postgresql/data'))
    fail('Legacy PostgreSQL credentials or data mount require manual migration.');
  result.services.postgres = {
    image: postgres.image, environment: { POSTGRES_DB: literal(pg.POSTGRES_DB), POSTGRES_USER: literal(pg.POSTGRES_USER),
      POSTGRES_PASSWORD_FILE: '/run/secrets/postgres-password' },
    volumes: [bind(path.join(data, 'postgres'), '/var/lib/postgresql/data'), bind('./postgres-password', '/run/secrets/postgres-password', true)],
    healthcheck: { test: ['CMD-SHELL', 'pg_isready -U "$$POSTGRES_USER" -d "$$POSTGRES_DB"'], interval: '5s', timeout: '3s', retries: 20 },
    restart: 'unless-stopped'
  };
  result.services.redis = { image: rendered.services.redis.image, command: ['redis-server', '--appendonly', 'yes'],
    volumes: [bind(path.join(data, 'redis'), '/data')],
    healthcheck: { test: ['CMD', 'redis-cli', 'ping'], interval: '5s', timeout: '3s', retries: 20 }, restart: 'unless-stopped' };
  // Redis persistence did not exist in the old shipped template; a new
  // directory may be created by Compose, never by the migration command.
  result.services.redis.volumes[0].bind.create_host_path = true;
  app.depends_on = { postgres: { condition: 'service_healthy' }, redis: { condition: 'service_healthy' } };
  return { result, postgresPassword: pg.POSTGRES_PASSWORD };
}

function writeOutput(directory, config, secrets, compose, postgresPassword) {
  const destination = path.join(directory, '.migration');
  // mkdir is exclusive: no existing folder, symlink or partially completed
  // migration can be silently overwritten.
  try { fs.mkdirSync(destination, { mode: 0o700 }); }
  catch { fail('Migration output already exists or cannot be created. No source files were changed.'); }
  try {
    const write = (file, value) => fs.writeFileSync(path.join(destination, file), value, { mode: 0o600, flag: 'wx' });
    write('appsettings.json', JSON.stringify(config, null, 2) + '\n');
    write('appsettings.schema.json', JSON.stringify(schema, null, 2) + '\n');
    write('compose.json', JSON.stringify(compose, null, 2) + '\n');
    fs.mkdirSync(path.join(destination, 'secrets'), { mode: 0o700 });
    for (const [key, value] of secrets) write(path.join('secrets', key), value);
    if (postgresPassword !== undefined) write('postgres-password', postgresPassword);
  } catch {
    fs.rmSync(destination, { recursive: true, force: true });
    fail('Could not publish private migration output. No source configuration was changed.');
  }
}

try {
  const [profile, source, envFile, image] = process.argv.slice(2);
  if (process.argv.length !== 6 || !['standalone', 'distributed'].includes(profile) ||
      !source || !envFile || !image || !/^[A-Za-z0-9./_:-]+(?:@sha256:[a-f0-9]{64})?$/.test(image) ||
      (!image.includes(':') && !image.includes('@')))
    fail('Usage: node scripts/migrate-deployment.mjs standalone|distributed OLD_DIRECTORY OLD_ENV_FILE COMPATIBLE_IMAGE_TAG_OR_DIGEST');
  const directory = fs.realpathSync(source);
  const input = fs.realpathSync(envFile);
  if (!fs.statSync(directory).isDirectory() || !fs.statSync(input).isFile()) fail('Invalid legacy source directory or env file.');
  if (!fs.existsSync(path.join(directory, 'data')) || !fs.statSync(path.join(directory, 'data')).isDirectory())
    fail('Original deployment data directory is missing. Do not initialize a replacement store.');
  const rendered = renderLegacy(profile, directory, input, image);
  const { config, secrets } = convert(rendered.services['hs-sql-agent'].environment);
  const { result, postgresPassword } = composeFor(profile, directory, rendered, image);
  writeOutput(directory, config, secrets, result, postgresPassword);
  console.log('Created private .migration/ configuration and Compose reference. Original files, data and keys were not changed.');
  console.log('Review the output privately; stop old workers, drain approvals, back up data and run config validate before starting.');
} catch (error) {
  // Only messages from explicit validation errors are suitable for display.
  // Filesystem/driver errors may contain arbitrary values or filenames.
  console.error('Migration refused: ' + (error instanceof MigrationError ? error.message
    : 'invalid input or filesystem operation; inspect source configuration privately.'));
  process.exitCode = 1;
}
, () => '$');
const bind = (source, target, readOnly = false) => ({
  type: 'bind', source: literal(source), target, read_only: readOnly, bind: { create_host_path: false }
});

function composeFor(profile, directory, rendered, image) {
  const data = path.join(directory, 'data');
  const original = rendered.services?.['hs-sql-agent'];
  if (!original?.volumes?.some(volume => volume.type === 'bind' && volume.source === data && volume.target === '/app/data'))
    fail('Unexpected legacy data mount; migrate custom storage manually.');
  const app = {
    image, ports: ['127.0.0.1:8080:8080'],
    volumes: [bind('./appsettings.json', '/app/appsettings.json', true),
      bind('./secrets', '/run/secrets', true), bind(data, '/app/data')],
    stop_grace_period: '60s', restart: 'unless-stopped',
    healthcheck: { test: ['CMD', 'curl', '--fail', '--silent', '--max-time', '3', 'http://127.0.0.1:8080/health/ready'],
      interval: '5s', timeout: '4s', retries: 24, start_period: '20s' }
  };
  const result = { name: 'hs-sql-agent-migrated', services: { 'hs-sql-agent': app } };
  if (profile === 'standalone') return { result };
  const postgres = rendered.services.postgres;
  const pg = postgres?.environment;
  if (!pg?.POSTGRES_DB || !pg.POSTGRES_USER || !pg.POSTGRES_PASSWORD || /[\0\r\n]/.test(pg.POSTGRES_PASSWORD) ||
      !postgres.volumes?.some(volume => volume.type === 'bind' && volume.source === path.join(data, 'postgres') &&
        volume.target === '/var/lib/postgresql/data'))
    fail('Legacy PostgreSQL credentials or data mount require manual migration.');
  result.services.postgres = {
    image: postgres.image, environment: { POSTGRES_DB: literal(pg.POSTGRES_DB), POSTGRES_USER: literal(pg.POSTGRES_USER),
      POSTGRES_PASSWORD_FILE: '/run/secrets/postgres-password' },
    volumes: [bind(path.join(data, 'postgres'), '/var/lib/postgresql/data'), bind('./postgres-password', '/run/secrets/postgres-password', true)],
    healthcheck: { test: ['CMD-SHELL', 'pg_isready -U "$$POSTGRES_USER" -d "$$POSTGRES_DB"'], interval: '5s', timeout: '3s', retries: 20 },
    restart: 'unless-stopped'
  };
  result.services.redis = { image: rendered.services.redis.image, command: ['redis-server', '--appendonly', 'yes'],
    volumes: [bind(path.join(data, 'redis'), '/data')],
    healthcheck: { test: ['CMD', 'redis-cli', 'ping'], interval: '5s', timeout: '3s', retries: 20 }, restart: 'unless-stopped' };
  // Redis persistence did not exist in the old shipped template; a new
  // directory may be created by Compose, never by the migration command.
  result.services.redis.volumes[0].bind.create_host_path = true;
  app.depends_on = { postgres: { condition: 'service_healthy' }, redis: { condition: 'service_healthy' } };
  return { result, postgresPassword: pg.POSTGRES_PASSWORD };
}

function writeOutput(directory, config, secrets, compose, postgresPassword) {
  const destination = path.join(directory, '.migration');
  // mkdir is exclusive: no existing folder, symlink or partially completed
  // migration can be silently overwritten.
  try { fs.mkdirSync(destination, { mode: 0o700 }); }
  catch { fail('Migration output already exists or cannot be created. No source files were changed.'); }
  try {
    const write = (file, value) => fs.writeFileSync(path.join(destination, file), value, { mode: 0o600, flag: 'wx' });
    write('appsettings.json', JSON.stringify(config, null, 2) + '\n');
    write('appsettings.schema.json', JSON.stringify(schema, null, 2) + '\n');
    write('compose.json', JSON.stringify(compose, null, 2) + '\n');
    fs.mkdirSync(path.join(destination, 'secrets'), { mode: 0o700 });
    for (const [key, value] of secrets) write(path.join('secrets', key), value);
    if (postgresPassword !== undefined) write('postgres-password', postgresPassword);
  } catch {
    fs.rmSync(destination, { recursive: true, force: true });
    fail('Could not publish private migration output. No source configuration was changed.');
  }
}

try {
  const [profile, source, envFile, image] = process.argv.slice(2);
  if (process.argv.length !== 6 || !['standalone', 'distributed'].includes(profile) ||
      !source || !envFile || !image || !/^[A-Za-z0-9./_:-]+(?:@sha256:[a-f0-9]{64})?$/.test(image) ||
      (!image.includes(':') && !image.includes('@')))
    fail('Usage: node scripts/migrate-deployment.mjs standalone|distributed OLD_DIRECTORY OLD_ENV_FILE COMPATIBLE_IMAGE_TAG_OR_DIGEST');
  const directory = fs.realpathSync(source);
  const input = fs.realpathSync(envFile);
  if (!fs.statSync(directory).isDirectory() || !fs.statSync(input).isFile()) fail('Invalid legacy source directory or env file.');
  const rendered = renderLegacy(profile, directory, input, image);
  const { config, secrets } = convert(rendered.services['hs-sql-agent'].environment);
  const { result, postgresPassword } = composeFor(profile, directory, rendered, image);
  writeOutput(directory, config, secrets, result, postgresPassword);
  console.log('Created private .migration/ configuration and Compose reference. Original files, data and keys were not changed.');
  console.log('Review the output privately; stop old workers, drain approvals, back up data and run config validate before starting.');
} catch (error) {
  // Only messages from explicit validation errors are suitable for display.
  // Filesystem/driver errors may contain arbitrary values or filenames.
  console.error('Migration refused: ' + (error.code || error instanceof TypeError || error instanceof SyntaxError
    ? 'invalid input or filesystem operation; inspect source configuration privately.' : error.message));
  process.exitCode = 1;
}
