const app = document.getElementById('app'), bar = document.getElementById('bar'), toastEl = document.getElementById('toast');

// h crea elementos sin pasar nunca por innerHTML: nombres, commits y logs son texto ajeno.
function h(tag, props = {}, ...kids) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(props ?? {})) {
    if (v == null || v === false) continue;
    if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k in el && typeof v !== 'string') el[k] = v;
    else el.setAttribute(k === 'cls' ? 'class' : k, v);
  }
  el.append(...kids.flat().filter(k => k != null && k !== false));
  return el;
}

let toastTimer;
function toast(msg) {
  toastEl.textContent = msg; toastEl.classList.add('on');
  clearTimeout(toastTimer); toastTimer = setTimeout(() => toastEl.classList.remove('on'), 5000);
}

// Parte de la ruta puede salir de la dirección de la página. Sin puntos, barras invertidas ni
// barras dobles, un enlace preparado no puede llevar la petición a otro sitio.
const API_PATH = /^(?:\/[\w-]+)+(?:\?[\w.~!*'()%=&-]*)?$/;

async function call(method, path, body) {
  if (!API_PATH.test(path)) throw new Error('No existe');
  const res = await fetch('/api' + path, {
    method, headers: body ? { 'Content-Type': 'application/json' } : {}, body: body ? JSON.stringify(body) : undefined,
  });
  const data = await res.json().catch(() => ({ error: 'Respuesta no válida del servidor' }));
  if (res.status === 401 && !path.startsWith('/login')) { void showLogin(); throw new Error('Inicia sesión'); }
  if (!res.ok) throw new Error(data.error);
  return data;
}

// act desactiva el botón mientras trabaja y muestra el error si lo hay: dentro del diálogo
// abierto, porque el fondo taparía el aviso flotante.
const act = fn => async ev => {
  ev.preventDefault();
  const b = ev.submitter ?? ev.currentTarget;
  const dlg = b.closest('dialog'), err = dlg?.querySelector('[role=alert]');
  b.disabled = true;
  if (err) err.hidden = true;
  try { await fn(ev); } catch (e) {
    if (dlg?.open) { err.textContent = e.message; err.hidden = false; } else toast(e.message);
  } finally { b.disabled = false; }
};

// openDialog abre un formulario en un diálogo modal, que se cierra cuando submit termina bien.
function openDialog(title, submit, fields, buttons, props) {
  const dlg = h('dialog', { onclose: () => dlg.remove(), 'aria-label': title, ...props }, h('form', { onsubmit: act(async () => { await submit(); dlg.close(); }) },
    h('h2', {}, title), ...fields, h('div', { cls: 'notice bad', role: 'alert', hidden: true }), h('div', { cls: 'actions' }, buttons)));
  document.body.append(dlg); dlg.showModal();
}
const cancelButton = props => h('button', { type: 'button', onclick: ev => ev.currentTarget.closest('dialog').close(), ...props }, 'Cancelar');

function formDialog(title, label, submit, ...fields) {
  openDialog(title, submit, fields, [h('button', { cls: 'primary' }, label), cancelButton()]);
}

// confirmDialog pide confirmación antes de submit. El foco empieza en «Cancelar», para que un Intro de más no confirme.
function confirmDialog(title, text, label, submit, cls = 'primary danger') {
  openDialog(title, submit, [h('p', { id: 'confirm-text' }, text)], [h('button', { cls }, label), cancelButton({ autofocus: true })],
    { role: 'alertdialog', 'aria-describedby': 'confirm-text' });
}
const closeDialogs = () => document.querySelectorAll('dialog').forEach(d => d.close());

const STATUS = {
  queued: ['En cola', 'busy'], running: ['Desplegando', 'busy'], success: ['Desplegado', 'ok'], failed: ['Falló', 'bad'],
  interrupted: ['Interrumpido', 'warn'], superseded: ['Sustituido', 'none'],
};
const TRIGGER = { manual: 'Manual', git: 'Cambio en Git', ci: 'CI', rollback: 'Vuelta atrás' };
const badge = (text, kind) => h('span', { cls: 'status ' + kind }, text);
const statusOf = d => d ? badge(...STATUS[d.status]) : badge('Sin desplegar', 'none');
const active = d => d && (d.status === 'queued' || d.status === 'running');
const rtf = new Intl.RelativeTimeFormat('es', { numeric: 'auto' });
function ago(t) {
  const s = (new Date(t) - Date.now()) / 1000;
  for (const [u, n] of [['day', 86400], ['hour', 3600], ['minute', 60]]) if (Math.abs(s) >= n) return rtf.format(Math.round(s / n), u);
  return 'ahora mismo';
}
const version = d => [d.commit?.slice(0, 7), d.tag].filter(Boolean).join(' · ');

let view = 0; // view cambia al navegar y descarta respuestas de la vista anterior
function show(...els) { app.replaceChildren(...els.filter(Boolean)); }

let me = null;
const ROLES = { viewer: 'Lector', operator: 'Operador', admin: 'Administrador' };
const can = role => { const o = ['viewer', 'operator', 'admin']; return o.indexOf(me?.role) >= o.indexOf(role); };

// ---- Tiempo real ----
// El servidor avisa de qué ha cambiado (state, containers:<stack>, log:<id>) y la vista pide
// solo eso. Si no hay conexión, por ejemplo porque un proxy no la admite, se sondea.
let stream, live = false, reconnect; // live: la conexión está abierta
let watching = null; // { run(topics), busy } de la vista actual; null si no se actualiza sola
let timer, updating = false;
const pending = new Set(); // avisos sin atender; '*' es todo

function connect() {
  if (stream || !me || document.hidden) return;
  clearTimeout(reconnect);
  const es = new EventSource('/api/events');
  stream = es;
  es.onopen = () => { live = true; changed('*'); }; // lo que cambiara sin conexión no se avisó
  es.onmessage = ev => changed(...JSON.parse(ev.data));
  es.onerror = () => {
    if (es !== stream) return;
    live = false; plan();
    if (es.readyState !== EventSource.CLOSED) return; // el navegador reintenta solo
    disconnect();
    // Rechazada: si es por la sesión, esto lleva a la entrada.
    const retry = () => { if (me) { clearTimeout(reconnect); reconnect = setTimeout(connect, 5000); } };
    call('GET', '/me').then(retry, retry);
  };
}
function disconnect() { clearTimeout(reconnect); stream?.close(); stream = null; live = false; }

function watch(w) { watching = w; if (w) changed(); else { clearTimeout(timer); pending.clear(); } }

// delay es la espera hasta la siguiente comprobación si nadie avisa antes.
function delay() {
  if (live) return 60000;
  return watching.busy ? 2000 : 15000;
}

// plan programa la siguiente comprobación. Con conexión solo refresca los «hace 5 minutos».
function plan(wait) {
  clearTimeout(timer);
  if (watching && !updating && !document.hidden) timer = setTimeout(() => changed('*'), wait ?? delay());
}

// changed apunta qué ha cambiado y, si no se está haciendo ya, actualiza la vista.
function changed(...topics) {
  for (const t of topics) pending.add(t);
  if (!updating && watching && !document.hidden) refresh().catch(e => console.error(e));
}

// refresh atiende los avisos de uno en uno; los que llegan entretanto se acumulan.
async function refresh() {
  updating = true;
  let wait;
  while (watching && pending.size) {
    const w = watching, now = new Set(pending);
    pending.clear();
    try { await w.run(now); } catch { if (w === watching) { wait = 5000; break; } }
  }
  updating = false; plan(wait);
}

// Una pestaña oculta no gasta conexión (con HTTP/1.1 el navegador solo admite 6) ni consultas.
document.addEventListener('visibilitychange', () => {
  if (document.hidden) { disconnect(); clearTimeout(timer); } else { connect(); changed('*'); }
});

// Sin HTTPS el navegador descarta la cookie de sesión y se volvería aquí sin explicación.
const needsHTTPS = () => !isSecureContext && h('div', { cls: 'notice bad' }, 'Abre Muelle con https://. Sin cifrar, el navegador no guarda la sesión y no podrás entrar.');

// ---- Llaves de acceso (passkeys) ----
// Solo existen con HTTPS y en navegadores que convierten sus datos a JSON.
const hasPasskeys = () => isSecureContext && !!window.PublicKeyCredential?.parseRequestOptionsFromJSON && !!PublicKeyCredential.prototype.toJSON;

// passkey espera al diálogo del navegador y traduce sus errores, que vienen en inglés.
async function passkey(ask) {
  try { return (await ask()).toJSON(); } catch (e) {
    if (e.name === 'InvalidStateError') throw new Error('Este dispositivo ya tiene una llave de acceso para tu usuario');
    if (e.name === 'NotAllowedError' || e.name === 'AbortError') throw new Error('No se ha usado ninguna llave de acceso: se ha cancelado o se ha agotado el tiempo');
    if (e.name === 'SecurityError') throw new Error('Las llaves de acceso necesitan que abras Muelle con un nombre de dominio, no con una dirección IP');
    console.error(e);
    throw new Error('El navegador no ha podido usar la llave de acceso');
  }
}

async function passkeyLogin() {
  const options = await call('POST', '/login/passkey/options');
  const credential = await passkey(() => navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(options) }));
  await call('POST', '/login/passkey', { credential });
  await route();
}

async function showLogin() {
  closeDialogs(); watch(null); disconnect(); const v = ++view; me = null; menuPage = null; bar.hidden = true;
  const { needed } = await call('GET', '/setup/status').catch(() => ({}));
  if (v !== view) return;
  if (needed) return setupUser();
  const user = h('input', { name: 'username', autocomplete: 'username', autocapitalize: 'none', spellcheck: 'false', required: true });
  const pw = h('input', { type: 'password', name: 'password', autocomplete: 'current-password', required: true });
  show(h('div', { cls: 'login' }, h('div', { cls: 'login-head' }, h('img', { src: 'icon.svg', alt: '' }), h('h1', {}, 'Muelle')), needsHTTPS(),
    h('form', { onsubmit: act(async () => { await call('POST', '/login', { username: user.value, password: pw.value }); await route(); }) },
      h('label', {}, 'Usuario', user), h('label', {}, 'Contraseña', pw),
      h('button', { cls: 'primary' }, 'Entrar'),
      hasPasskeys() && [h('div', { cls: 'or' }, 'o'), h('button', { type: 'button', onclick: act(passkeyLogin) }, 'Usar una llave de acceso')])));
  user.focus();
}

// ---- Asistente inicial ----
const setupHead = (n, title, text) => h('div', { cls: 'setup-head' }, h('p', { cls: 'muted' }, `Configuración inicial · paso ${n} de 3`), h('h1', {}, title), h('p', { cls: 'muted' }, text));

function setupUser() {
  const initial = h('input', { type: 'password', name: 'initial', required: true, autocomplete: 'off' });
  const user = h('input', { name: 'username', value: 'admin', autocomplete: 'username', autocapitalize: 'none', spellcheck: 'false', required: true });
  const pw = h('input', { type: 'password', name: 'password', autocomplete: 'new-password', minlength: '12', required: true });
  const again = h('input', { type: 'password', name: 'again', autocomplete: 'new-password', required: true });
  show(h('div', { cls: 'setup narrow' }, setupHead(1, 'Crea tu usuario', 'Será el administrador de Muelle. Después podrás añadir más usuarios.'), needsHTTPS(),
    h('form', { onsubmit: act(async () => {
      if (pw.value !== again.value) throw new Error('Las dos contraseñas no coinciden');
      await call('POST', '/setup', { initial: initial.value, username: user.value, password: pw.value });
      if (location.hash === '#/setup/repo') await route(); else location.hash = '#/setup/repo';
    }) },
      h('label', {}, 'Contraseña inicial', h('small', {}, 'La que pusiste en MUELLE_PASSWORD. Si la dejaste vacía, está en el registro del contenedor: docker logs muelle'), initial),
      h('label', {}, 'Usuario', user),
      h('label', {}, 'Contraseña nueva', h('small', {}, 'Al menos 12 caracteres y distinta de la inicial.'), pw),
      h('label', {}, 'Repite la contraseña', again),
      h('button', { cls: 'primary' }, 'Crear usuario'))));
  initial.focus();
}

async function setupView(v, step, id) {
  if (!can('admin')) { location.hash = '#/'; return; }
  const skip = text => h('a', { href: '#/' }, text);
  if (step === 'stacks') {
    const { repos } = await call('GET', '/state');
    const repo = repos.find(r => r.id === id);
    if (!repo) { location.hash = '#/setup/repo'; return; }
    const picker = await stackPicker(repo);
    if (v !== view) return;
    show(h('div', { cls: 'setup' }, setupHead(3, 'Elige los stacks', 'Añadirlos no despliega nada ni toca los contenedores que ya tengas.'),
      h('div', { cls: 'panel' }, picker), h('p', {}, skip('Elegirlos más tarde'))));
    return;
  }
  const repo = repoForm();
  show(h('div', { cls: 'setup' }, setupHead(2, 'Conecta tu repositorio', 'El repositorio Git que contiene tus ficheros compose.'),
    h('form', { onsubmit: act(async () => { location.hash = '#/setup/stacks/' + await repo.save(); }) }, repo.fields, h('button', { cls: 'primary' }, 'Continuar')), h('p', {}, skip('Hacerlo más tarde'))));
}

const stackPath = name => '/stacks/' + encodeURIComponent(name);

async function deploy(name, body = {}) {
  await call('POST', `${stackPath(name)}/deploy`, body);
  if (location.hash === '#/stack/' + name) await route(); else location.hash = '#/stack/' + name;
}

// ---- Lista de stacks ----
async function stacksView(v) {
  const w = { run: async topics => { if (topics.has('*') || topics.has('state')) await paintStacks(v, w); } };
  await paintStacks(v, w);
  if (v === view) watch(w);
}

async function paintStacks(v, w) {
  const { stacks, repos, warning } = await call('GET', '/state');
  if (v !== view) return;
  w.busy = stacks.some(s => active(s.last));
  show(
    h('div', { cls: 'head' }, h('h1', { cls: 'grow' }, 'Stacks'),
      can('operator') && repos.length > 0 && h('button', { onclick: act(async () => {
        const rs = await Promise.allSettled(repos.map(r => call('POST', `/repos/${r.id}/check`)));
        const bad = rs.find(r => r.status === 'rejected');
        toast(bad ? bad.reason.message : 'Repositorios comprobados'); await route();
      }) }, 'Buscar cambios'),
      can('admin') && h('a', { cls: 'button', href: '#/repos' }, 'Añadir stacks')),
    warning && h('div', { cls: 'notice bad' }, warning),
    ...repos.filter(r => r.lastError).map(r => h('div', { cls: 'notice' }, `${r.url}: ${r.lastError}`)),
    stacks.length ? h('div', { cls: 'list' }, stacks.map(s => h('div', { cls: 'row stack' },
      h('div', {}, h('a', { cls: 'name', href: '#/stack/' + s.name }, s.name),
        h('small', {}, s.autoDeploy ? 'Automático desde Git' : 'Manual o CI')),
      h('div', {}, statusOf(s.last)),
      h('div', { cls: 'info' }, s.last ? [
        h('div', { cls: 'clip', title: s.last.error || s.last.message }, s.last.error || s.last.message || '…'),
        h('small', {}, [ago(s.last.finished ?? s.last.created), version(s.last), s.pending && 'cambios sin desplegar', updateCount(s.updates)].filter(Boolean).join(' · ')),
      ] : h('small', {}, [s.file, updateCount(s.updates)].filter(Boolean).join(' · '))),
      h('div', { cls: 'actions' }, can('operator') && h('button', { cls: s.pending ? 'primary' : '', disabled: active(s.last), onclick: act(() => deploy(s.name)) }, 'Desplegar')),
    ))) : h('div', { cls: 'list empty' }, h('h2', {}, 'Todavía no hay stacks'),
      h('p', { cls: 'muted' }, can('admin') ? 'Añade un repositorio Git con ficheros compose y elige cuáles quieres gestionar desde aquí.' : 'Un administrador tiene que añadirlos.'),
      can('admin') && h('a', { cls: 'button', href: '#/repos' }, 'Añadir un repositorio')));
}

const updateCount = n => n > 0 && (n === 1 ? '1 actualización de imagen' : `${n} actualizaciones de imágenes`);

// ---- Detalle de un stack ----
async function stackView(v, name) {
  const data = await call('GET', stackPath(name));
  if (v !== view) return;
  const s = data.stack, live = h('div');
  const out = h('div');
  const env = h('textarea', { spellcheck: 'false', autocomplete: 'off', placeholder: 'POSTGRES_PASSWORD=…' }); env.value = s.env;
  const tagVar = h('input', { value: s.tagVar, required: true, spellcheck: 'false' });
  const auto = h('input', { type: 'checkbox', checked: s.autoDeploy });
  const hookURL = `https://<host-de-webhooks>/hooks/stack/${name}`;
  show(
    h('div', { cls: 'head' },
      h('div', { cls: 'grow' }, h('h1', {}, name), h('span', { cls: 'muted mono' }, s.file)),
      can('operator') && h('button', { onclick: act(async () => {
        out.replaceChildren(h('pre', {}, 'Simulando…'));
        const r = await call('POST', `${stackPath(name)}/preview`);
        out.replaceChildren(h('p', { cls: 'help' }, 'Simulación: no se ha tocado ningún contenedor ni descargado ninguna imagen.'), h('pre', {}, r.output));
      }) }, 'Simular'),
      can('operator') && h('button', { onclick: act(async () => {
        const r = await call('GET', `${stackPath(name)}/logs`);
        out.replaceChildren(h('pre', {}, r.output || 'Sin registros.')); out.firstChild.scrollTop = 1e9;
      }) }, 'Ver logs'),
      can('operator') && h('button', { cls: 'primary', onclick: act(() => deploy(name)) }, 'Desplegar')),
    out, live,
    ...(can('admin') ? [
    h('h2', {}, 'Configuración'),
    h('form', { onsubmit: act(async () => {
      await call('PUT', stackPath(name), { env: env.value, tagVar: tagVar.value, autoDeploy: auto.checked });
      toast('Guardado. Las variables se aplican en el próximo despliegue.');
    }) },
      h('label', { cls: 'check' }, auto, h('span', {}, 'Desplegar al cambiar en Git',
        h('small', {}, 'Solo si cambia algo dentro de la carpeta de este stack.'))),
      h('label', {}, 'Variables de entorno', h('small', {}, 'Se añaden al .env del repositorio y tienen prioridad. Se guardan solo en el NAS.'), env),
      h('label', {}, 'Variable del tag', h('small', {}, 'La que recibe la versión enviada por CI, por ejemplo LYDIUS_VERSION.'), tagVar),
      h('button', { cls: 'primary' }, 'Guardar')),
    h('details', { cls: 'panel' }, h('summary', {}, 'Desplegar desde CI'),
      h('p', { cls: 'help' }, 'Guarda el secreto en tu CI como MUELLE_TOKEN. El tag es opcional.'),
      h('pre', {}, `curl -fsS -X POST ${hookURL} \\\n  -H "Authorization: Bearer $MUELLE_TOKEN" \\\n  -d '{"tag":"1.2.3"}'`),
      h('button', { onclick: act(async () => copy(s.hookSecret)) }, 'Copiar secreto')),
    h('h2', {}, 'Quitar de Muelle'),
    h('p', { cls: 'muted' }, 'Los contenedores, volúmenes y datos siguen como están.'),
    h('button', { cls: 'danger', onclick: () => confirmDialog(`¿Quitar ${name} de Muelle?`, 'Se pierde su historial y sus variables, pero los contenedores siguen funcionando.', 'Quitar', async () => {
      await call('DELETE', stackPath(name)); location.hash = '#/';
    }) }, 'Quitar stack')] : []));
  await liveView(v, name, live, data);
}

// liveView repinta solo lo que cambia, para no pisar lo que se esté escribiendo en el formulario.
async function liveView(v, name, el, data) {
  const logs = { open: null, byId: new Map() }, seen = new Set(); // seen: despliegues cuyo registro ya se abrió solo
  // Notas de versión abiertas, por servicio. Se conserva el elemento al repintar, con lo que se haya desplegado en él.
  const notes = {
    open: new Map(),
    toggle: async s => {
      if (!notes.open.delete(s.service)) notes.open.set(s.service, notesPanel(await call('GET', `${stackPath(name)}/notes?service=${encodeURIComponent(s.service)}`)));
      paint();
    },
    check: async () => {
      const r = await call('POST', `${stackPath(name)}/updates`), n = r.services.filter(hasUpdate).length;
      data.updates = r; notes.open.clear(); paint();
      toast(n ? updateCount(n) : 'No hay imágenes nuevas');
    },
  };
  const paint = () => { if (v === view) paintLive(name, el, data, logs, toggle, notes); };
  const toggle = async id => { logs.open = logs.open === id ? 0 : id; if (logs.open) await loadLog(logs); paint(); };
  const update = async () => {
    const last = data.deployments[0];
    w.busy = active(last);
    logs.open ??= can('operator') && last?.status === 'failed' ? last.id : null;
    if (can('operator') && active(last) && !seen.has(last.id)) { logs.open = last.id; seen.add(last.id); }
    if (logs.open) await loadLog(logs);
    paint();
  };
  const w = { run: async topics => {
    if (['*', 'state', 'containers:' + name].some(t => topics.has(t))) {
      data = await call('GET', stackPath(name));
      if (v === view) await update();
    } else if (logs.open && topics.has('log:' + logs.open)) {
      await loadLog(logs);
      if (v === view) growLog(el, logs.byId.get(logs.open)?.text);
    }
  } };
  await update().catch(() => { pending.add('*'); });
  if (v === view) watch(w);
}

async function loadLog(logs) {
  const id = logs.open;
  if (!logs.byId.has(id)) logs.byId.set(id, { text: '', offset: 0 });
  const l = logs.byId.get(id);
  // Ya terminado, llega en trozos y no habrá más avisos: se lee hasta el final.
  while (!l.done) {
    const { offset } = l, r = await call('GET', `/deployments/${id}/log?offset=${offset}`);
    if (l.offset !== offset) continue; // otra lectura simultánea se adelantó
    l.text += r.text; l.offset = r.offset; l.done = !active(r) && r.text === '';
    if (active(r)) return;
  }
}

const atEnd = pre => pre.scrollTop + pre.clientHeight > pre.scrollHeight - 30;

// growLog añade solo lo nuevo: repintarlo todo varias veces por segundo haría perder clics y selecciones.
function growLog(el, text) {
  const pre = el.querySelector('pre');
  if (!pre || !text) return;
  const stick = atEnd(pre), shown = pre.textContent;
  if (text.startsWith(shown)) pre.append(text.slice(shown.length)); else pre.textContent = text;
  if (stick) pre.scrollTop = 1e9;
}

const hasUpdate = s => s.rebuilt || s.newerTag;

function updateText(s) {
  const out = [];
  if (s.rebuilt) {
    const to = s.latest && s.latest !== s.version ? ` (${s.latest})` : '';
    out.push(`Hay una imagen más reciente${to}. ` + (s.pinned ? 'Cambia el digest en el compose para usarla.' : 'Se instala al desplegar.'));
  }
  if (s.newerTag) out.push(`Hay una versión más nueva: ${s.newerTag}. Cambia el tag en el compose para usarla.`);
  return out;
}

function updatesSection(u, notes) {
  const shown = (u?.services ?? []).filter(s => hasUpdate(s) || s.error);
  return [
    h('div', { cls: 'head section' }, h('h2', { cls: 'grow' }, 'Actualizaciones'),
      can('operator') && h('button', { onclick: act(notes.check) }, 'Buscar actualizaciones')),
    shown.length > 0 && h('div', { cls: 'list' }, shown.map(s => h('div', { cls: 'row update' },
      h('div', {}, h('strong', {}, s.service), h('small', { cls: 'mono' }, s.image)),
      h('div', { cls: 'info' }, updateText(s).map(t => h('div', {}, t)),
        s.version && h('small', {}, 'En marcha: ' + s.version),
        s.error && h('small', {}, 'No se ha podido comprobar del todo: ' + s.error)),
      h('div', { cls: 'actions' },
        hasUpdate(s) && h('button', { cls: 'quiet', 'aria-expanded': String(notes.open.has(s.service)), onclick: act(() => notes.toggle(s)) }, 'Novedades')),
      notes.open.get(s.service)))),
    h('p', { cls: 'help' }, u ? `${shown.length ? 'Comprobado' : 'Sin imágenes nuevas. Comprobado'} ${ago(u.checked)}.` : 'Aún no se ha comprobado.'),
  ].filter(Boolean);
}

const external = (href, text) => h('a', { href, target: '_blank', rel: 'noreferrer' }, text);

function notesHeading(n) {
  if (!n.releases.length) return 'El proyecto no publica notas de versión en GitHub.';
  if (!n.to) return 'No se puede relacionar tu imagen con las versiones publicadas. Estas son las últimas:';
  return n.from === n.to ? `Las dos imágenes son de la versión ${n.to}:` : `Cambios de ${n.from} a ${n.to}:`;
}

// notesPanel enseña el Markdown tal cual: lo escribe gente ajena y así no hay HTML que limpiar.
const notesPanel = n => h('div', { cls: 'notes' }, h('p', {}, notesHeading(n)),
  n.releases.map((r, i) => h('details', { open: i === 0 },
    h('summary', {}, r.name || r.tag_name, h('small', {}, ago(r.published_at))),
    h('div', { cls: 'notes-body' }, r.body?.trim() || 'Sin descripción.'), external(r.html_url, 'Ver en GitHub'))),
  h('p', {}, n.more && 'Hay más versiones que no se muestran aquí. ', external(n.url, 'Todas las versiones')));

function paintLive(name, el, data, logs, toggle, notes) {
  const current = data.summary.current;
  const old = el.querySelector('pre'), stick = !old || atEnd(old), top = old?.scrollTop;
  el.replaceChildren(
    data.dockerError ? h('div', { cls: 'notice bad' }, data.dockerError) : '',
    data.summary.pending ? h('div', { cls: 'notice' }, 'Hay cambios en Git que aún no se han desplegado.') : '',
    h('h2', {}, 'Contenedores'),
    data.containers?.length ? h('div', { cls: 'list' }, data.containers.map(c => h('div', { cls: 'row cont' },
      h('strong', {}, c.name), containerStatus(c), h('span', { cls: 'mono muted info' }, c.image))))
      : h('p', { cls: 'muted' }, 'No hay contenedores de este proyecto en el NAS.'),
    ...updatesSection(data.updates, notes),
    h('h2', {}, 'Despliegues'),
    data.deployments.length ? h('div', { cls: 'list' }, data.deployments.map(d => h('div', { cls: 'row deploy' },
      h('span', { cls: 'muted' }, '#' + d.id), statusOf(d),
      h('div', { cls: 'info' }, h('div', { cls: 'clip', title: d.message }, d.message || '…'),
        h('small', {}, [TRIGGER[d.trigger] + (d.rollbackOf ? ` a #${d.rollbackOf}` : '') + (d.user ? ` por ${d.user}` : ''), version(d)].filter(Boolean).join(' · ')),
        d.error && h('small', {}, d.error)),
      h('small', {}, ago(d.finished ?? d.created)),
      h('div', { cls: 'actions' },
        can('operator') && d.status === 'success' && d.id !== current?.id && h('button', { onclick: () => confirmDialog(`¿Volver ${name} al despliegue #${d.id}?`, 'Se usan el compose y las imágenes de entonces. Los datos y las variables de Muelle no cambian.', 'Volver a este',
          () => deploy(name, { rollbackOf: d.id }), 'primary') }, 'Volver a este'),
        can('operator') && d.started && h('button', { cls: 'quiet', 'aria-expanded': String(logs.open === d.id), onclick: act(() => toggle(d.id)) }, 'Registro')),
      logs.open === d.id && logs.byId.has(d.id) && logRow(logs.byId.get(d.id).text))))
      : h('p', { cls: 'muted' }, 'Aún no se ha desplegado con Muelle. Usa «Simular» para ver qué cambiaría.'));
  const pre = el.querySelector('pre');
  if (pre) pre.scrollTop = stick ? 1e9 : top;
}
const logRow = text => h('pre', { cls: 'log', tabindex: '0' }, text || 'Esperando…');

function containerStatus(c) {
  if (c.state === 'exited' && c.exitCode === 0) return badge('Terminado', 'none');
  if (c.state !== 'running') return badge(c.state === 'restarting' ? 'Reiniciándose' : `Parado (${c.exitCode})`, 'bad');
  if (c.health === 'unhealthy') return badge('No responde', 'bad');
  if (c.health === 'starting') return badge('Arrancando', 'busy');
  return badge(c.health ? 'Sano' : 'En marcha', 'ok');
}

async function copy(text) {
  // El portapapeles solo existe con HTTPS; en la red local se muestra para copiarlo a mano.
  if (navigator.clipboard) { await navigator.clipboard.writeText(text); toast('Copiado'); }
  else {
    const value = h('input', { value: text, readonly: '', cls: 'mono', onfocus: () => value.select() });
    openDialog('Copiar secreto', () => {}, [h('label', {}, 'Copia este valor', h('small', {}, 'Sin HTTPS, el navegador no deja copiarlo automáticamente.'), value)], [h('button', {}, 'Cerrar')]);
  }
}

// ---- Repositorios ----
// repoForm da los campos y la función que guarda; los usan el asistente y el diálogo de añadir.
function repoForm() {
  const url = h('input', { type: 'url', required: true, placeholder: 'https://github.com/usuario/stacks' });
  const branch = h('input', { value: 'main', required: true });
  const token = h('input', { type: 'password', autocomplete: 'off' });
  const save = async () => (await call('POST', '/repos', { url: url.value, branch: branch.value, token: token.value })).id;
  return { save, fields: [
    h('div', { cls: 'fields' }, h('label', {}, 'URL', url), h('label', {}, 'Rama', branch)),
    h('label', {}, 'Token de acceso', h('small', {}, 'Solo para repositorios privados. En GitHub, un token «fine-grained» con permiso Contents de solo lectura.'), token),
  ] };
}

function addRepo() {
  const { fields, save } = repoForm();
  formDialog('Añadir repositorio', 'Añadir', async () => { await save(); toast('Repositorio añadido'); await route(); }, ...fields);
}

async function reposView(v) {
  const { repos } = await call('GET', '/state');
  if (v !== view) return;
  show(h('div', { cls: 'head' }, h('h1', { cls: 'grow' }, 'Repositorios'), h('button', { cls: 'primary', onclick: addRepo }, 'Añadir repositorio')),
    ...repos.map(repoPanel),
    !repos.length && h('div', { cls: 'list empty' }, h('h2', {}, 'Todavía no hay repositorios'),
      h('p', { cls: 'muted' }, 'Añade el repositorio Git que contiene tus ficheros compose.')));
}

function scanNote(f) {
  if (f.added) return ' ya añadido';
  return f.running ? ' ya funciona en el NAS' : '';
}

async function stackPicker(r) {
  const list = await call('GET', `/repos/${r.id}/scan`);
  const rows = list.map(f => ({ f, on: h('input', { type: 'checkbox', disabled: f.added, checked: f.added, 'aria-label': f.file }), name: h('input', { value: f.name, disabled: f.added, 'aria-label': 'Nombre de ' + f.file }) }));
  return h('div', {}, h('p', { cls: 'help' }, 'El nombre es el proyecto de Docker Compose. Si el stack ya funciona en el NAS, debe coincidir con el que tiene allí: con otro nombre, los contenedores chocarían y los volúmenes con nombre empezarían vacíos.'),
    ...rows.map(({ f, on, name }) => h('div', { cls: 'scan' }, on, h('div', {}, h('span', { cls: 'mono' }, f.file),
      h('small', { cls: 'muted' }, scanNote(f))), name)),
    list.length ? h('button', { cls: 'primary', onclick: act(async () => {
      const stacks = rows.filter(x => x.on.checked && !x.f.added).map(x => ({ file: x.f.file, name: x.name.value.trim() }));
      if (!stacks.length) throw new Error('Marca al menos un stack');
      await call('POST', '/stacks', { repoId: r.id, stacks }); location.hash = '#/';
    }) }, 'Añadir los marcados') : h('p', {}, 'No hay ningún compose.yaml ni docker-compose.yml en esta rama.'));
}

function tokenFor(r) {
  const token = h('input', { type: 'password', autocomplete: 'off', required: !r.hasToken });
  formDialog(r.hasToken ? 'Cambiar token' : 'Añadir token', 'Guardar', async () => {
    await call('PUT', '/repos/' + r.id, { token: token.value }); toast('Token actualizado'); await route();
  }, h('label', {}, 'Nuevo token de acceso', r.hasToken && h('small', {}, 'Déjalo vacío para quitarlo.'), token));
}

function repoPanel(r) {
  const found = h('div');
  const scan = async () => found.replaceChildren(await stackPicker(r));
  return h('div', { cls: 'panel' },
    h('div', { cls: 'head' }, h('div', { cls: 'grow' }, h('strong', { cls: 'mono' }, r.url),
      h('small', { cls: 'help' }, `Rama ${r.branch} · ${r.head.slice(0, 7)} · comprobado ${ago(r.lastCheck)}`)),
      h('button', { onclick: act(scan) }, 'Elegir stacks'),
      h('button', { onclick: () => tokenFor(r) }, r.hasToken ? 'Cambiar token' : 'Añadir token'),
      h('button', { cls: 'danger', onclick: () => confirmDialog('¿Quitar este repositorio de Muelle?', r.url, 'Quitar', async () => { await call('DELETE', '/repos/' + r.id); await route(); }) }, 'Quitar')),
    r.lastError && h('div', { cls: 'notice bad' }, r.lastError), found,
    h('details', {}, h('summary', {}, 'Webhook de GitHub (opcional)'),
      h('p', { cls: 'help' }, 'Sin él, los cambios se detectan por sondeo. Para que sea inmediato, crea en GitHub un webhook con el evento «push», tipo application/json y estos datos:'),
      h('pre', {}, `https://<host-de-webhooks>/hooks/repo/${r.id}`),
      h('button', { onclick: act(async () => copy(r.hookSecret)) }, 'Copiar secreto')));
}

// ---- Usuarios ----
const roleSelect = role => { const el = h('select', {}, Object.entries(ROLES).map(([k, v]) => h('option', { value: k }, v))); el.value = role; return el; };

async function usersView(v) {
  const users = await call('GET', '/users');
  if (v !== view) return;
  show(h('div', { cls: 'head' }, h('h1', { cls: 'grow' }, 'Usuarios'), h('button', { cls: 'primary', onclick: addUser }, 'Añadir usuario')),
    h('div', { cls: 'list' }, users.map(u => {
      const save = async change => {
        try { await call('PUT', '/users/' + u.id, { role: u.role, disabled: u.disabled, ...change }); } finally { me = null; await route(); }
      };
      const sel = roleSelect(u.role);
      sel.setAttribute('aria-label', 'Rol de ' + u.username);
      sel.onchange = () => save({ role: sel.value }).catch(e => toast(e.message));
      return h('div', { cls: 'row user' },
        h('div', {}, h('strong', {}, u.username), u.id === me.id && ' (tú)',
          h('small', {}, u.lastLogin ? 'Último acceso ' + ago(u.lastLogin) : 'Nunca ha entrado')),
        badge(u.disabled ? 'Desactivado' : 'Activo', u.disabled ? 'none' : 'ok'), h('div', { cls: 'info' }, sel),
        h('div', { cls: 'actions' },
          u.id !== me.id && h('button', { onclick: act(() => passwordFor(u)) }, 'Contraseña'),
          u.id !== me.id && h('button', { onclick: act(() => save({ disabled: !u.disabled })) }, u.disabled ? 'Activar' : 'Desactivar'),
          u.id !== me.id && h('button', { cls: 'danger', onclick: () => confirmDialog(`¿Eliminar a ${u.username}?`, 'Dejará de poder entrar en Muelle.', 'Eliminar', async () => {
            await call('DELETE', '/users/' + u.id); await route();
          }) }, 'Eliminar')));
    })));
}

function addUser() {
  const name = h('input', { required: true, autocomplete: 'off', autocapitalize: 'none', spellcheck: 'false' });
  const pw = h('input', { type: 'password', required: true, minlength: '12', autocomplete: 'new-password' });
  const role = roleSelect('viewer');
  formDialog('Añadir usuario', 'Añadir', async () => {
    await call('POST', '/users', { username: name.value, password: pw.value, role: role.value }); toast('Usuario añadido'); await route();
  },
    h('div', { cls: 'fields' }, h('label', {}, 'Usuario', name), h('label', {}, 'Rol', role)),
    h('label', {}, 'Contraseña inicial', h('small', {}, 'Al menos 12 caracteres. Podrá cambiarla en su cuenta.'), pw),
    h('p', { cls: 'help' }, 'Lector: ve el estado y el historial. Operador: además despliega, vuelve atrás y lee los registros. Administrador: además gestiona stacks, variables, repositorios y usuarios.'));
}

function passwordFor(u) {
  const pw = h('input', { type: 'password', required: true, minlength: '12', autocomplete: 'new-password' });
  formDialog('Cambiar contraseña', 'Cambiar', async () => {
    await call('PUT', '/users/' + u.id, { role: u.role, disabled: u.disabled, password: pw.value }); toast('Contraseña cambiada. Se han cerrado sus sesiones y retirado sus llaves de acceso.');
  }, h('label', {}, `Nueva contraseña para ${u.username}`, h('small', {}, 'Al menos 12 caracteres. Se cerrarán sus sesiones y tendrá que volver a crear sus llaves de acceso.'), pw));
}

// ---- Avisos ----
async function notificationsView(v) {
  const n = await call('GET', '/settings/notifications');
  if (v !== view) return;
  const check = checked => h('input', { type: 'checkbox', checked });
  const enabled = check(n.enabled), deployments = check(n.deployments), containers = check(n.containers), updates = check(n.updates);
  const url = h('input', { type: 'url', value: n.url, autocomplete: 'off', spellcheck: 'false' });
  const format = h('select', {}, h('option', { value: 'ntfy' }, 'ntfy'), h('option', { value: 'webhook' }, 'Webhook (JSON)'));
  format.value = n.ntfy ? 'ntfy' : 'webhook';
  format.onchange = () => { url.placeholder = format.value === 'ntfy' ? 'https://ntfy.sh/mi-tema' : 'https://ejemplo.com/avisos'; };
  format.onchange();
  const { fields, value } = headersField(n.hasHeaders, 'Opcionales, una por línea, para un servidor que pida credenciales. No se vuelven a mostrar.');
  enabled.onchange = () => { url.required = enabled.checked; };
  enabled.onchange();
  const option = (input, title, text) => h('label', { cls: 'check' }, input, h('span', {}, title, h('small', {}, text)));
  show(h('div', { cls: 'head' }, h('h1', { cls: 'grow' }, 'Avisos')),
    h('p', { cls: 'muted' }, 'Muelle te avisa en el móvil, o donde quieras, de lo que pasa cuando no miras esta web.'),
    n.problem && h('div', { cls: 'notice bad' }, 'El servidor de avisos ' + n.problem),
    h('form', { onsubmit: act(async () => {
      const saved = await call('PUT', '/settings/notifications', {
        enabled: enabled.checked, ntfy: format.value === 'ntfy', url: url.value, headers: value(),
        deployments: deployments.checked, containers: containers.checked, updates: updates.checked,
      });
      if (saved.problem) toast('Guardado, pero el envío falla');
      else toast(saved.enabled ? 'Guardado. Debe llegarte un aviso de prueba.' : 'Avisos desactivados');
      await route();
    }) },
      h('label', { cls: 'check' }, enabled, h('span', {}, 'Enviar avisos')),
      h('div', { cls: 'fields' }, h('label', {}, 'Dirección', url), h('label', {}, 'Formato', format)),
      ...fields,
      option(deployments, 'Despliegues', 'Los que fallan o se interrumpen, y el primero correcto después.'),
      option(containers, 'Contenedores', 'Los que llevan dos minutos sin funcionar, y cuando se recuperan.'),
      option(updates, 'Imágenes nuevas', 'Una vez por cada versión.'),
      h('button', { cls: 'primary' }, 'Guardar')));
}

// ---- Telemetría ----
// headersField pide cabeceras que no se vuelven a mostrar. value() es null si se conservan las guardadas.
function headersField(saved, help) {
  const headers = h('textarea', { spellcheck: 'false', autocomplete: 'off', placeholder: saved ? 'Hay cabeceras guardadas. Escribe para sustituirlas.' : 'Authorization: Bearer …' });
  const remove = h('input', { type: 'checkbox', onchange: () => { headers.disabled = remove.checked; } });
  return {
    fields: [h('label', {}, 'Cabeceras', h('small', {}, help), headers),
      saved && h('label', { cls: 'check' }, remove, h('span', {}, 'Quitar las cabeceras guardadas'))].filter(Boolean),
    value: () => remove.checked ? '' : headers.value.trim() || null,
  };
}

async function telemetryView(v) {
  const t = await call('GET', '/settings/telemetry');
  if (v !== view) return;
  const enabled = h('input', { type: 'checkbox', checked: t.enabled });
  const endpoint = h('input', { type: 'url', value: t.endpoint, placeholder: 'http://otel-collector:4317' });
  const protocol = h('select', {}, h('option', { value: 'grpc' }, 'gRPC (puerto 4317)'), h('option', { value: 'http' }, 'HTTP (puerto 4318)'));
  protocol.value = t.http ? 'http' : 'grpc';
  const { fields, value } = headersField(t.hasHeaders, 'Opcionales, una por línea, para un colector que pida credenciales. No se vuelven a mostrar.');
  enabled.onchange = () => { endpoint.required = enabled.checked; };
  endpoint.required = t.enabled;
  show(h('div', { cls: 'head' }, h('h1', { cls: 'grow' }, 'Telemetría')),
    h('p', { cls: 'muted' }, 'Envía las trazas, las métricas y el registro de Muelle a un colector de OpenTelemetry.'),
    t.problem && h('div', { cls: 'notice bad' }, 'El colector ' + t.problem),
    h('form', { onsubmit: act(async () => {
      const saved = await call('PUT', '/settings/telemetry', { enabled: enabled.checked, endpoint: endpoint.value, http: protocol.value === 'http', headers: value() });
      toast(saved.problem ? 'Guardado, pero el envío falla' : 'Telemetría guardada'); await route();
    }) },
      h('label', { cls: 'check' }, enabled, h('span', {}, 'Enviar telemetría')),
      h('div', { cls: 'fields' }, h('label', {}, 'Dirección del colector', endpoint), h('label', {}, 'Protocolo OTLP', protocol)),
      ...fields,
      h('button', { cls: 'primary' }, 'Guardar')));
}

// ---- Imágenes privadas ----
async function registryView(v) {
  const { username } = await call('GET', '/settings/registry');
  if (v !== view) return;
  const user = h('input', { required: true, value: username, autocomplete: 'off', autocapitalize: 'none', spellcheck: 'false' });
  const token = h('input', { type: 'password', required: true, autocomplete: 'off', placeholder: 'ghp_…' });
  show(h('div', { cls: 'head' }, h('h1', { cls: 'grow' }, 'Imágenes privadas')),
    h('p', { cls: 'muted' }, 'Inicia sesión en GitHub Container Registry para descargar tus imágenes privadas de ghcr.io y buscar sus actualizaciones.'),
    username && h('div', { cls: 'list mb-3' }, h('div', { cls: 'row grid-cols-[minmax(0,1fr)_auto]' },
      h('div', { cls: 'min-w-0 wrap-anywhere' }, h('strong', {}, username), h('small', {}, 'Sesión iniciada en ghcr.io')),
      h('button', { cls: 'danger', onclick: () => confirmDialog('¿Cerrar la sesión en ghcr.io?', 'Muelle no podrá descargar imágenes privadas. Los contenedores en marcha siguen igual.', 'Cerrar sesión', async () => {
        await call('DELETE', '/settings/registry'); toast('Sesión cerrada'); await route();
      }) }, 'Cerrar sesión'))),
    h('form', { onsubmit: act(async () => {
      await call('PUT', '/settings/registry', { username: user.value, token: token.value }); toast('Sesión iniciada en ghcr.io'); await route();
    }) },
      h('label', {}, 'Usuario de GitHub', user),
      h('label', {}, 'Token', h('small', {}, 'Un token classic con permiso read:packages: ghcr.io no admite los fine-grained. No se vuelve a mostrar.'), token),
      h('button', { cls: 'primary' }, username ? 'Sustituir' : 'Iniciar sesión')));
}

function addPasskey() {
  const name = h('input', { required: true, maxlength: '64', autocomplete: 'off', placeholder: 'Móvil, portátil…' });
  const pw = h('input', { type: 'password', required: true, autocomplete: 'current-password' });
  formDialog('Añadir llave de acceso', 'Continuar', async () => {
    const options = await call('POST', '/me/passkeys/options', { current: pw.value });
    const credential = await passkey(() => navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(options) }));
    await call('POST', '/me/passkeys', { name: name.value, credential }); toast('Llave de acceso añadida'); await route();
  },
    h('label', {}, 'Nombre', h('small', {}, 'Para reconocerla en esta lista.'), name),
    h('label', {}, 'Contraseña actual', pw));
}

const passkeyRow = k => h('div', { cls: 'row grid-cols-[minmax(0,1fr)_auto]' },
  h('div', { cls: 'min-w-0 wrap-anywhere' }, h('strong', {}, k.name),
    h('small', {}, `Añadida ${ago(k.createdAt)} · ` + (k.lastUsed ? 'usada ' + ago(k.lastUsed) : 'sin usar'))),
  h('button', { cls: 'danger', 'aria-label': 'Eliminar ' + k.name, onclick: () => confirmDialog(`¿Eliminar la llave de acceso «${k.name}»?`, 'Dejará de servir para entrar.', 'Eliminar', async () => {
    await call('DELETE', '/me/passkeys/' + k.id); await route();
  }) }, 'Eliminar'));

async function accountView(v) {
  const keys = await call('GET', '/me/passkeys');
  if (v !== view) return;
  const cur = h('input', { type: 'password', required: true, autocomplete: 'current-password' });
  const pw = h('input', { type: 'password', required: true, minlength: '12', autocomplete: 'new-password' });
  const user = h('input', { value: me.username, autocomplete: 'username', hidden: true });
  show(h('div', { cls: 'head' }, h('div', {}, h('h1', {}, me.username), h('span', { cls: 'muted' }, ROLES[me.role])),
      h('button', { cls: 'ml-auto md:hidden', onclick: act(logout) }, 'Salir')),
    h('h2', {}, 'Llaves de acceso'),
    h('p', { cls: 'muted' }, 'Una llave de acceso (passkey) te deja entrar con la huella, la cara o el PIN de tu dispositivo, sin escribir la contraseña.'),
    keys.length > 0 && h('div', { cls: 'list mb-3' }, keys.map(passkeyRow)),
    hasPasskeys() ? h('button', { onclick: addPasskey }, 'Añadir llave de acceso') : h('p', { cls: 'help' }, 'Este navegador no permite añadirlas.'),
    h('h2', {}, 'Cambiar contraseña'),
    h('form', { onsubmit: act(async ev => {
      const f = ev.target; await call('PUT', '/me/password', { current: cur.value, new: pw.value }); f.reset(); toast('Contraseña cambiada. Se han cerrado tus otras sesiones.');
    }) }, user, h('label', {}, 'Contraseña actual', cur), h('label', {}, 'Contraseña nueva', h('small', {}, 'Al menos 12 caracteres.'), pw), h('button', { cls: 'primary' }, 'Cambiar')));
}

// ---- Rutas ----
const VIEWS = { repos: reposView, users: usersView, notifications: notificationsView, telemetry: telemetryView, registry: registryView, account: accountView, setup: setupView };
// El nombre sale de la dirección y acaba en la ruta de la API: con «..» un enlace preparado
// dirigiría las peticiones a otra parte. Es la misma regla que aplica el servidor.
const STACK_NAME = /^[a-z0-9][a-z0-9_-]{0,62}$/;
function viewFor(page, arg) {
  if (page === 'stack' && STACK_NAME.test(arg)) return stackView;
  return Object.hasOwn(VIEWS, page) ? VIEWS[page] : stacksView;
}

// paintBar muestra el usuario y marca en el menú la página actual.
function paintBar(page) {
  bar.hidden = false;
  document.getElementById('avatar').textContent = me.username[0];
  document.getElementById('account-name').textContent = me.username;
  document.getElementById('account-role').textContent = ROLES[me.role];
  settingsOpen.hidden = submenu.hidden = !can('admin');
  const current = '#/' + (page === 'stack' ? '' : page);
  for (const a of bar.querySelectorAll('.nav-item[href]')) {
    if (a.hash === current) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  }
  if (menuPage !== page) { menuPage = page; showSettings(can('admin') && !!submenu.querySelector('[aria-current]')); }
}

async function route() {
  watch(null);
  const v = ++view, [, page = '', arg] = location.hash.split('/'), id = location.hash.split('/')[3];
  try {
    me ??= await call('GET', '/me');
    if (v !== view) return;
    connect();
    paintBar(page);
    await viewFor(page, arg)(v, arg, id);
  } catch (e) { if (v === view) show(h('div', { cls: 'notice bad' }, e.message)); }
}
async function logout() {
  try { await call('POST', '/logout'); } catch (e) {
    // Sin me, la sesión ya había caducado. Si no, sigue abierta y hay que decirlo.
    if (me) { toast('No se ha podido cerrar la sesión: ' + e.message); return; }
  }
  await showLogin();
}
document.getElementById('logout').onclick = logout;

// Los ajustes entran deslizándose en el sitio del menú principal.
const menu = document.getElementById('menu'), submenu = document.getElementById('submenu');
const settingsOpen = document.getElementById('settings-open'), settingsBack = document.getElementById('settings-back');
let menuPage; // página para la que se eligió el menú: al repintarla se respeta lo que haya abierto el usuario
function showSettings(open) { menu.toggleAttribute('data-settings', open); settingsOpen.setAttribute('aria-expanded', String(open)); }
// El botón pulsado desaparece: el foco pasa al equivalente. Sin preventScroll, el navegador movería el panel de golpe.
settingsOpen.onclick = () => { showSettings(true); settingsBack.focus({ preventScroll: true }); };
settingsBack.onclick = () => { showSettings(false); settingsOpen.focus({ preventScroll: true }); };
addEventListener('hashchange', closeDialogs);
addEventListener('hashchange', route);
void route();
