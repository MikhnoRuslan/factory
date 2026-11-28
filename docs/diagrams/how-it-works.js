// Source of docs/diagrams/how-it-works.png. Render:
//   node ~/.claude/skills/dark-diagram/scripts/render.mjs docs/diagrams/how-it-works.js docs/diagrams/how-it-works.png
const d = Diagram({width: 2600, height: 1880, theme: 'dark'});
d.title('КАК РАБОТАЕТ DARK FACTORY', 'Задача проходит этапы от вопросов до PR; проверяет всегда другой провайдер, человек нужен только на развилках');
d.legend([['accent', 'основной путь'], ['ext', 'внешние системы'], ['warn', 'возврат или стоп', true], ['muted', 'внутри фабрики']]);

// ---------- row A: input and core ----------
d.group(50, 180, 520, 300, 'ВХОД · ИСТОЧНИКИ');
d.group(630, 180, 1920, 300, 'ЯДРО · ЛОКАЛЬНЫЙ СЕРВЕР');

const owner = d.ext(80, 240, 460, {icon: 'user', title: 'ВЛАДЕЛЕЦ', sub: 'задача в Factory UI · ответы · решения'});
const trackers = d.ext(80, 360, 460, {icon: 'ticket', title: 'JIRA · GITHUB ISSUES', sub: 'webhooks · вопросы комментарием'});

const api = d.card(670, 230, 420, {icon: 'globe', title: 'FACTORY API + UI', h: 210,
  chips: [['ASP.NET Core', true], 'React'], sub: ['REST · SignalR · webhooks', 'live-статус, логи, токены']});
const db = d.card(1130, 230, 420, {icon: 'db', title: 'FACTORY DB', h: 210,
  chips: [['PostgreSQL', true]], sub: ['задачи, шаги, события', 'профили, память, токены']});
const orch = d.card(1590, 230, 440, {icon: 'cpu', title: 'ORCHESTRATOR', hl: true, h: 210,
  chips: [['.NET worker', true], 'state machine'], sub: ['маршрут по JSON шагов', 'до 2 задач на проект · worktree']});
const profile = d.card(2070, 230, 450, {icon: 'file', title: 'ПРОФИЛЬ ПРОЕКТА', h: 210,
  chips: [['.factory/', true], 'UI'], sub: ['шаги, модели, гейты, пороги', 'свои шаги и hooks']});

d.arrow([[owner.r, owner.cy], [api.x - 2, owner.cy]], {color: 'ext', label: 'задачи', at: [605, owner.cy - 10]});
d.arrow([[trackers.r, trackers.cy], [api.x - 2, trackers.cy]], {color: 'ext', label: 'webhooks', at: [605, trackers.cy - 10]});
d.arrow([[api.r, 335], [db.x - 2, 335]], {both: true});
d.arrow([[orch.x, 335], [db.r + 2, 335]], {both: true});
d.arrow([[orch.r, 335], [profile.x - 2, 335]], {});

// ---------- row B: the pipeline ----------
const GY = 540, GH = 880, CY = 600, STEP = 200, CH = 182;
d.group(50, GY, 600, GH, 'ЭТАП 1 · ПОДГОТОВКА');
d.group(690, GY, 600, GH, 'ЭТАП 2 · ПРОИЗВОДСТВО');
d.group(1330, GY, 600, GH, 'ЭТАП 3 · ПРИЁМКА');
d.group(1970, GY, 580, GH, 'ЭТАП 4 · ВЫПУСК');

const card = (x, i, w, o) => d.card(x, CY + i * STEP, w, {h: CH, ...o});
const refine = card(90, 0, 520, {icon: 'message', title: 'REFINEMENT', chips: [['Claude · Opus 5.5', true]], sub: ['вопросы в UI или в тикете']});
const plan = card(90, 1, 520, {icon: 'layers', title: 'PLANNING', chips: [['Claude', true], 'Codex: альт. план'], sub: ['план, файлы, риски']});
const approve = card(90, 2, 520, {icon: 'check', title: 'УТВЕРЖДЕНИЕ ПЛАНА', hl: 'warn', chips: ['человек'], sub: ['только для ручных задач']});

const impl = card(730, 0, 520, {icon: 'code', title: 'IMPLEMENT', hl: true, chips: [['Claude · Opus 5.5', true]], sub: ['код в worktree · раунд = коммит']});
const tests = card(730, 1, 520, {icon: 'bug', title: 'WRITE TESTS', chips: [['Claude · Sonnet 5.5', true]], sub: ['тесты к изменению']});
const critic = card(730, 2, 520, {icon: 'eye', title: 'CRITIC', chips: [['Codex · GPT-6.2-Sol', true]], sub: ['принять или вернуть, до 3 раундов']});
const judge = card(730, 3, 520, {icon: 'scale', title: 'JUDGE', chips: [['Codex · GPT-6.2-Astra', true]], sub: ['после 3 раундов: раунд или STOP']});

const gates = card(1370, 0, 520, {icon: 'gauge', title: 'ГЕЙТЫ ТЕСТОВ', chips: [['build', true], 'выкл. в профиле'], sub: ['unit · integration · mutation · coverage']});
const sec = card(1370, 1, 520, {icon: 'shield', title: 'SECURITY', chips: [['обязательно', true]], sub: ['SAST · SCA · secrets · review']});
const verdict = card(1370, 2, 520, {icon: 'scale', title: 'ВЕРДИКТ', chips: ['baseline на main'], sub: ['упало: фикс по отчёту, до 3 раз']});

const publish = card(2010, 0, 500, {icon: 'branch', title: 'PUBLISH PR', chips: [['GitHub · Bitbucket', true], 'необязателен'], sub: ['push ветки и PR']});
const merge = card(2010, 1, 500, {icon: 'rocket', title: 'AUTO-MERGE?', chips: ['профиль'], sub: ['или PR ждёт ревью']});
const result = card(2010, 2, 500, {icon: 'check', title: 'ИТОГ', hl: true, chips: [['merged', true], 'PR', 'ветка'], sub: ['без PR: ветка готова']});

const down = (a, b, o = {}) => d.arrow([[a.cx, a.b], [a.cx, b.y - 2]], o);
d.arrow([[orch.cx, orch.b], [orch.cx, 520], [refine.cx, 520], [refine.cx, refine.y - 2]], {color: 'accent', label: 'запускает задачу', at: [1100, 510]});
down(refine, plan, {color: 'accent'});
down(plan, approve, {color: 'accent'});
d.arrow([[approve.r, approve.cy], [670, approve.cy], [670, impl.cy], [impl.x - 2, impl.cy]], {color: 'accent'});
down(impl, tests, {color: 'accent'});
down(tests, critic, {color: 'accent'});
down(critic, judge, {});
d.arrow([[critic.x, critic.cy], [710, critic.cy], [710, impl.cy + 30], [impl.x - 2, impl.cy + 30]], {color: 'warn', dash: true, label: 'вернуть', at: [705, tests.cy, 'end']});
d.arrow([[critic.r, critic.cy], [1310, critic.cy], [1310, gates.cy], [gates.x - 2, gates.cy]], {color: 'accent'});
down(gates, sec, {color: 'accent'});
down(sec, verdict, {color: 'accent'});
// A failed acceptance goes back to Implement with the report (fix loop, up to 3 times).
d.arrow([[verdict.x, verdict.cy + 30], [1350, verdict.cy + 30], [1350, 575], [impl.cx + 150, 575], [impl.cx + 150, impl.y - 2]], {color: 'danger', dash: true, label: 'фикс по отчёту', at: [1200, 567]});
d.arrow([[verdict.r, verdict.cy - 20], [1950, verdict.cy - 20], [1950, publish.cy], [publish.x - 2, publish.cy]], {color: 'accent'});
d.arrow([[verdict.r, verdict.cy + 30], [result.x - 2, verdict.cy + 30]], {dash: true, label: 'Publish выкл.', at: [1950, verdict.cy + 55]});
down(publish, merge, {color: 'accent'});
down(merge, result, {color: 'accent'});

// ---------- row C: people and memory ----------
d.group(50, 1480, 600, 340, 'ЧЕЛОВЕК · INBOX');
d.group(690, 1480, 1860, 340, 'ПАМЯТЬ ПРОЕКТА · ADR-0018');

const inbox = d.card(90, 1540, 520, {icon: 'bell', title: 'ЖДЁТ ЧЕЛОВЕКА', hl: 'warn', h: 220,
  chips: ['UI', 'письмо Graph'], sub: ['вопросы · план · STOP', 'ревью PR · факты памяти']});
const MW = 290, GAP = 92, MY = 1540, MH = 220;
const mem = (i, o) => d.card(720 + i * (MW + GAP), MY, MW, {h: MH, ...o});
const cand = mem(0, {icon: 'spark', title: 'КАНДИДАТЫ', chips: ['learnings[]'], sub: ['только с обоснованием', 'проверено кодом']});
const curator = mem(1, {icon: 'search', title: 'КУРАТОР', chips: [['Haiku 5.5', true]], sub: ['догадки · дубли', 'противоречия']});
const okay = mem(2, {icon: 'scale', title: 'ПРОТИВОРЕЧИЯ', hl: 'warn', chips: ['человек'], sub: ['оба факта рядом', 'принять · оставить · оба']});
const facts = mem(3, {icon: 'book', title: 'ФАКТЫ', chips: [['Factory DB', true]], sub: ['по областям · журнал', 'lint по расписанию']});
const pkg = mem(4, {icon: 'folder', title: 'В КАЖДЫЙ ШАГ', hl: true, chips: [['.factory-run/memory', true]], sub: ['индекс + релевантные', 'бюджет токенов']});
d.arrow([[cand.r, cand.cy], [curator.x - 2, curator.cy]], {});
d.arrow([[curator.r, curator.cy], [okay.x - 2, curator.cy]], {color: 'warn', dash: true, label: 'спор', at: [curator.r + GAP / 2, curator.cy - 10]});
d.arrow([[okay.r, okay.cy], [facts.x - 2, okay.cy]], {label: 'решение', at: [okay.r + GAP / 2, okay.cy - 10]});
// Grounded and undisputed: applied at once, past the conflicts.
d.arrow([[curator.cx, curator.b], [curator.cx, MY + MH + 30], [facts.cx, MY + MH + 30], [facts.cx, facts.b + 2]], {color: 'accent', label: 'обосновано, без спора: сразу', at: [okay.cx, MY + MH + 22]});
d.arrow([[facts.r, facts.cy], [pkg.x - 2, facts.cy]], {color: 'accent'});

d.arrow([[judge.x, judge.cy], [660, judge.cy], [660, 1450], [inbox.cx, 1450], [inbox.cx, inbox.y - 2]], {color: 'warn', dash: true, label: 'STOP', at: [600, 1442, 'end']});
d.arrow([[result.cx, result.b], [result.cx, 1450], [cand.cx, 1450], [cand.cx, cand.y - 2]], {dash: true, label: 'задача завершена', at: [1700, 1442]});

d.done();
