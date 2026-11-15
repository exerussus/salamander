using System;
using Dsl.Text;
using System.Collections.Generic;
using Dsl.Codegen;
using Dsl.Semantics;

namespace Dsl.Runtime
{
    /// <summary>
    /// Ядро исполнения скриптов. Владеет программой, пулом файберов,
    /// планировщиком (таймеры + следующий тик + очередь запуска), строками,
    /// сущностями и коллекциями. Полностью engine-agnostic: адаптер Unity
    /// лишь качает Tick/Raise и подписывает колбэки логов.
    ///
    /// Семантика (W3-стиль):
    ///  - RaiseEvent запускает обработчики НЕМЕДЛЕННО до первой приостановки;
    ///  - spawn/ActivateTrigger ставят файбер в очередь, он стартует после
    ///    того, как текущий приостановится (без реентерабельности);
    ///  - Tick(dt) будит таймеры и «wait until»-файберы.
    /// </summary>
    public sealed partial class ScriptEngine : IHostContext
    {
        public HostRegistry Host { get; }
        public StringTable Strings { get; private set; }
        public EntityRegistry Entities { get; } = new EntityRegistry();
        public CollectionStore Collections { get; } = new CollectionStore();

        private readonly FiberPool _fibers = new FiberPool();
        private readonly Vm _vm;
        private CompiledProgram _prog;
        private Variant[] _statics = Array.Empty<Variant>();
        private int[] _litIds = Array.Empty<int>();

        private bool[] _triggerEnabled = Array.Empty<bool>();
        private bool[] _moduleEnabled = Array.Empty<bool>();
        private readonly Dictionary<string, int> _moduleIndex = new Dictionary<string, int>();

        /// <summary>Включён ли модуль по индексу программы (гейт версий модов в мерж-цепочках).</summary>
        internal bool IsModuleEnabledAt(int index) =>
            (uint)index < (uint)_moduleEnabled.Length && _moduleEnabled[index];

        // планировщик
        private readonly Queue<long> _runQueue = new Queue<long>();
        private readonly List<long> _nextTick = new List<long>();
        private double[] _timerTime = new double[64];
        private long[] _timerFiber = new long[64];
        private int _timerCount;

        // фаза Raise: буфер аргументов + список обработчиков (реентерабельно за счёт диапазонов)
        private Variant[] _raiseArgs = new Variant[16];
        private int _raiseArgCount;
        private readonly List<long> _pendingHandlers = new List<long>();

        private Fiber _current;
        private double _time;
        private float _dt;

        /// <summary>
        /// КТО СЕЙЧАС ИСПОЛНЯЕТ И ЧЕЙ ФАЙБЕР (RPG, ревью 2026-10-18, SC-05). Хостовый метод не знает, из какого
        /// файбера его позвали, а API вида «Count заполняет буфер, At(i) читает» ломается, когда между вызовами
        /// исполняется кто-то ещё: вложенное событие из хоста или wait внутри цикла. По этой паре хост держит
        /// буфер на файбер. Вне исполнения скрипта — null и 0.
        /// </summary>
        public static ScriptEngine Executing => _executing;

        // ВНЕ ИСПОЛНЕНИЯ — null; CurrentFiberKey тогда −1.

        [ThreadStatic] private static ScriptEngine _executing;

        /// <summary>Ключ текущего файбера (с версией — у переиспользованного слота другой). −1 — вне файбера.</summary>
        public long CurrentFiberKey => _current == null ? -1L : FiberPool.Pack(_current);

        /// <summary>Жив ли файбер с этим ключом (для уборки хостовых буферов по файберу).</summary>
        public bool IsFiberAlive(long key) => key >= 0L && _fibers.ResolvePacked(key) != null;

        /// <summary>Порог динамических строк, после которого Tick запускает свип. 0 — отключить.</summary>
        public int StringSweepThreshold = 4096;

        /// <summary>Порог живых коллекций, после которого Tick запускает свип. 0 — отключить.</summary>
        public int CollectionSweepThreshold = 4096;

        /// <summary>
        /// Порог живых сущностей реестра, после которого Tick запускает свип (RPG, VM-01). 0 — не собирать
        /// сущности вовсе (прежнее поведение: отпускаются только по InvalidateEntity).
        /// </summary>
        public int EntitySweepThreshold = 4096;

        // ===== бюджет исполнения ===========================================

        /// <summary>Суммарный лимит инструкций скриптов на один Tick (≈ кадр).
        /// Дренаж очереди останавливается при исчерпании; недоделанные файберы
        /// продолжат в следующем тике. Так один кривой мод не роняет FPS.</summary>
        public long TickInstructionBudget = 5_000_000;

        /// <summary>Слайс одного запуска файбера: не даёт одному файберу выесть
        /// весь бюджет тика за раз, обеспечивает честный round-robin.</summary>
        public int MaxInstructionsPerFiberRun = 200_000;

        /// <summary>
        /// Обработчики Raise и OnSubscribe исполняются сразу и целиком в любом модуле, а не только в синхронном.
        /// Нужно хосту, который читает черновик события сразу после Raise (заполненные скриптом поля): отложенный
        /// бюджетом тика обработчик оставил бы черновик недособранным, а его хвост дописал бы поля в черновик
        /// чужого события. Такой обработчик получает полный слайс MaxInstructionsPerFiberRun в счёт бюджета тика
        /// (бюджет уходит в минус); от бесконечного цикла страхуют слайс и StuckInstructionLimit.
        /// По умолчанию выключено: кооперативный обработчик откладывается бюджетом, как раньше, с предупреждением.
        /// </summary>
        public bool RaiseRunsToCompletion;

        /// <summary>Потолок НОВЫХ файберов (spawn/activate) за тик — защита от спавн-бомбы.</summary>
        public int MaxFibersStartedPerTick = 4096;

        /// <summary>
        /// Потолок инструкций для инициализации: чанк &lt;init&gt; (статики) и сброс
        /// полей подписки listener. Ждать они не могут, но МОГУТ звать скриптовые
        /// функции — а значит и зациклиться. Без конечного предела такой
        /// инициализатор вешает LoadProgram/Attach без диагностики.
        /// </summary>
        public int InitInstructionLimit = 5_000_000;

        /// <summary>
        /// Предел глубины скриптовых вызовов внутри файбера (защита от рекурсии,
        /// которая съедает память раньше, чем срабатывает бюджет инструкций).
        /// </summary>
        public int MaxCallDepth
        {
            get => _vm.MaxCallDepth;
            set => _vm.MaxCallDepth = value;
        }

        /// <summary>Что делать с файбером, упёршимся в бюджет (см. BudgetPolicy).</summary>
        public BudgetPolicy Policy = BudgetPolicy.CarryOverThenKill;

        /// <summary>Для CarryOverThenKill: сколько тиков подряд у бюджета → kill.</summary>
        public int BudgetKillThreshold = 300;

        /// <summary>
        /// Порог «залипшего цикла»: если файбер исполнил столько инструкций, НЕ
        /// дойдя ни до одной кооперативной точки (wait/wait until/spawn-yield),
        /// он считается бесконечным циклом без ожидания и убивается немедленно —
        /// не дожидаясь BudgetKillThreshold тиков и не вешая кадр. Это ловит
        /// while(true) без эффективного wait (в т.ч. когда wait until мгновенно
        /// истинно). По умолчанию — один полный per-run cap: честная тяжёлая
        /// работа успевает приостановиться, спин — нет.
        /// </summary>
        public long StuckInstructionLimit = 200_000;

        /// <summary>
        /// Предел ВЛОЖЕННОСТИ запусков файберов. Raise исполняет обработчики
        /// немедленно, поэтому цепочка «скрипт → хостовый метод → Raise → скрипт → …»
        /// растит нативный стек C#. MaxCallDepth её не видит (он считает кадры внутри
        /// одного файбера), бюджет инструкций — тоже (на уровень уходит пара десятков
        /// инструкций), и раньше такая рекурсия кончалась StackOverflowException,
        /// которую в .NET поймать нельзя: падал весь процесс. Классический случай —
        /// обработчик OnDamage, наносящий урон. Сверх предела обработчик НЕ
        /// запускается, в OnError уходит сообщение.
        /// </summary>
        public int MaxNestedRunDepth = 64;
        private int _runDepth;

        /// <summary>Детальная разбивка инструкций по триггерам. В релизе держите
        /// off (горячий путь платит только за общий счётчик тика), в редакторе on.</summary>
        public bool EnableProfiling = false;

        /// <summary>Поднимается, когда файбер убит политикой бюджета. Аргумент — id
        /// триггера-владельца (или -1). Редакторское окно подсвечивает виновника.</summary>
        public event Action<int> OnBudgetExceeded;

        // ===== счётчики =====================================================

        private long _tickInstrLeft;
        private EngineStats _tick;       // накопители за текущий тик
        private TriggerRuntimeStats[] _trigStats = Array.Empty<TriggerRuntimeStats>();
        private int[] _aliveByTrigger = Array.Empty<int>(); // переиспользуемый буфер

        // ===== подписки listener =====
        // Экземпляр подписки: пулируемый блок полей + хэндл цели + версия (хэндлы
        // Subscription протухают на detach, как у файберов).
        private sealed class Attachment
        {
            public int Index;
            public int Version;
            public int ListenerId = -1;
            public Variant Target;
            public long TargetKey;
            public Variant[] Fields;
            public bool Active;
            public bool Finalizing;
        }

        private readonly List<Attachment> _attachments = new List<Attachment>();
        private readonly Stack<int> _freeAttachments = new Stack<int>();
        private Stack<Variant[]>[] _attachFieldPools = Array.Empty<Stack<Variant[]>>();
        private readonly Dictionary<long, List<int>> _subsByEntity = new Dictionary<long, List<int>>();
        // Снапшоты списка подписок на время detach/dispatch. ПУЛ, а не одно поле:
        // OnUnsubscribe может вызвать хост, тот — поднять событие или инвалидировать
        // другую сущность, и вложенный обход очищал общий список посреди внешнего
        // foreach → InvalidOperationException улетала в код игры, часть подписок
        // оставалась висеть, а Entities.Invalidate не выполнялся вовсе.
        private readonly Stack<List<int>> _subScratchPool = new Stack<List<int>>();
        private List<int> RentSubScratch(List<int> source)
        {
            var l = _subScratchPool.Count > 0 ? _subScratchPool.Pop() : new List<int>();
            l.Clear();
            l.AddRange(source);
            return l;
        }
        private void ReturnSubScratch(List<int> l) { l.Clear(); _subScratchPool.Push(l); }
        private int _liveAttachments;

        private static long PackEntity(Variant v) => ((long)v.Version << 32) | (uint)v.Index;

        // ===== архетипы =====
        private readonly Dictionary<string, int> _archKindByName = new Dictionary<string, int>();

        /// <summary>Поля одного блока-архетипа: имя → слот в _statics (порядок объявления).</summary>
        private sealed class ArchConsts
        {
            public static readonly ArchConsts Empty = new ArchConsts();
            public string[] Names = Array.Empty<string>();
            public int[] Slots = Array.Empty<int>();
        }

        // [kindId][archIndex] — «рецепт» сущности: что модер объявил в блоке.
        // Строится один раз в LoadProgram (см. BuildArchetypeConstIndex).
        private ArchConsts[][] _archConsts = Array.Empty<ArchConsts[]>();

        private sealed class TriggerRuntimeStats
        {
            public long TimesFired;
            public long FibersSpawned;
            public double LastFiredTime;
            public long ErrorCount;
            public string LastError;
            public long InstructionsThisTick;
            public long InstructionsTotal;
        }

        public event Action<string> OnLog;
        public event Action<string> OnWarn;
        public event Action<string> OnError;

        public double Time => _time;
        public bool IsLoaded => _prog != null;

        /// <summary>
        /// Язык сообщений движка: OnError/OnWarn, тексты исключений, трейсы.
        /// Начальное значение — <see cref="HostRegistry.Language"/>; можно менять в любой момент.
        /// </summary>
        public Language Language { get; set; }

        internal string T(string ru, string en) => Loc.T(Language, ru, en);

        public ScriptEngine(HostRegistry host)
        {
            Language = host?.Language ?? Language.Ru;
            Host = host;
            Strings = new StringTable();
            _vm = new Vm(this);
        }

        // ===================================================================
        // Загрузка / горячая замена программы
        // ===================================================================

        public void LoadProgram(CompiledProgram prog)
        {
            // атомарная замена: гасим всё старое, ставим новое
            KillAllFibers();
            _runQueue.Clear();
            _nextTick.Clear();
            _timerCount = 0;
            Collections.Clear();

            Strings = new StringTable();
            _stringSweepFloor = 0;
            _collectionSweepFloor = 0;
            _litIds = new int[prog.StringLiterals.Length];
            for (int i = 0; i < prog.StringLiterals.Length; i++)
                _litIds[i] = Strings.Intern(prog.StringLiterals[i]);
            Strings.FreezeStatics();
            _hotLitFrom = int.MaxValue; // литералов после заморозки нет (их дописывает только TryHotSwap)

            _statics = new Variant[Math.Max(1, prog.StaticCount)];
            _prog = prog;
            _vm.Prog = prog;
            _vm.Statics = _statics;
            _vm.LitIds = _litIds;

            // режим модулей — в плоский массив один раз: проверка стоит на создании
            // каждого обработчика, а цепочка _prog?.ModuleSynchronous + границы на
            // горячем пути заметна (−3…5 % на пустом обработчике)
            _moduleSync = new bool[prog.Modules.Length];
            var syncFlags = prog.ModuleSynchronous;
            if (syncFlags != null)
                Array.Copy(syncFlags, _moduleSync, Math.Min(syncFlags.Length, _moduleSync.Length));

            _triggerEnabled = new bool[prog.Triggers.Length];
            for (int i = 0; i < prog.Triggers.Length; i++)
                _triggerEnabled[i] = !prog.Triggers[i].StartDisabled;

            _trigStats = new TriggerRuntimeStats[prog.Triggers.Length];
            for (int i = 0; i < _trigStats.Length; i++) _trigStats[i] = new TriggerRuntimeStats();
            _aliveByTrigger = new int[prog.Triggers.Length];
            _tick = default;
            // Raise до первого Tick обязан исполняться немедленно (контракт событий):
            // выдаём полный бюджет сразу, первый Tick пополнит его как обычно
            _tickInstrLeft = TickInstructionBudget;
            _raiseDeferWarned = false;
            _tickedSinceLoad = false;

            // подписки принадлежат программе — при (пере)загрузке всё сбрасывается жёстко
            _subsByEntity.Clear();
            _errorsSeen.Clear();
            _freeAttachments.Clear();
            for (int i = _attachments.Count - 1; i >= 0; i--)
            {
                var a = _attachments[i];
                a.Active = false; a.Finalizing = false; a.Fields = null; a.ListenerId = -1; a.Version++;
                _freeAttachments.Push(i);
            }
            _liveAttachments = 0;
            _attachFieldPools = new Stack<Variant[]>[prog.Listeners.Length];
            for (int i = 0; i < _attachFieldPools.Length; i++) _attachFieldPools[i] = new Stack<Variant[]>();

            _archKindByName.Clear();
            for (int i = 0; i < prog.ArchetypeKinds.Length; i++)
                _archKindByName[prog.ArchetypeKinds[i].Name] = i;
            BuildArchetypeConstIndex();

            _moduleIndex.Clear();
            _moduleEnabled = new bool[prog.Modules.Length];
            for (int i = 0; i < prog.Modules.Length; i++)
            {
                _moduleIndex[prog.Modules[i]] = i;
                _moduleEnabled[i] = true;
            }

            RunInit();
        }

        private void RunInit()
        {
            ApplyStaticDefaults();
            var f = CreateFiber(CompiledProgram.InitFuncIndex, null, 0, 0, -1);
            _current = f;
            f.State = FiberState.Running;
            // инициализаторам даём щедрый, но КОНЕЧНЫЙ лимит: ждать они не могут,
            // а вот вызвать зациклившуюся функцию — вполне
            var r = _vm.Run(f, InitInstructionLimit);
            _current = null;
            if (r == RunResult.Waited || r == RunResult.Yielded)
                OnError?.Invoke(T("<init>: инициализаторы полей не должны ждать (wait) — инициализация прервана.",
                    "<init>: field initializers must not wait — initialization aborted."));
            else if (r == RunResult.OutOfBudget)
                OnError?.Invoke(T($"<init>: инициализация статических полей не уложилась в {InitInstructionLimit} " +
                                "инструкций и прервана — вероятно, инициализатор вызывает зацикленную функцию.",
                    $"<init>: static field initialization did not fit into {InitInstructionLimit} " +
                    "instructions and was aborted — the initializer probably calls a looping function."));
            _fibers.Return(f);
        }

        /// <summary>
        /// Значения по умолчанию из контракта вида — ДО &lt;init&gt;: инициализатор
        /// блока пишет в тот же слот и перекрывает дефолт сам собой. Зовётся и из
        /// LoadState (он тоже гоняет RunInit), поэтому readonly-константы после
        /// загрузки сейва берутся из ТЕКУЩЕЙ программы, а не из сохранённой.
        /// </summary>
        private void ApplyStaticDefaults()
        {
            var defs = _prog.StaticDefaults;
            if (defs == null) return;
            int n = Math.Min(defs.Length, _statics.Length);
            for (int i = 0; i < n; i++)
            {
                var d = defs[i];
                if (d.IsNil) continue;
                // строковый дефолт лежит как индекс в пуле литералов — настоящий
                // id в StringTable раздан только что, при загрузке программы
                _statics[i] = d.Type == VariantType.Str
                    ? Variant.Str(_litIds[d.StrId])
                    : d;
            }
        }

        // ===================================================================
        // Тик и события
        // ===================================================================

        /// <summary>Один игровой тик: будим спящих, гоняем очередь. Сбрасывает
        /// бюджет инструкций и per-tick счётчики — считайте это «началом кадра».</summary>
        public void Tick(float dt)
        {
            // NaN/Infinity отравляют _time навсегда (NaN + x = NaN): ни один таймер
            // больше не просыпается. Отрицательный шаг крутит часы назад. Такой dt —
            // ошибка хоста; тик отрабатывает с нулевым шагом, время не портится.
            if (float.IsNaN(dt) || float.IsInfinity(dt) || dt < 0f)
            {
                OnWarn?.Invoke(T("Tick: недопустимый шаг времени " +
                               dt.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                               " — тик выполнен с dt = 0.",
                    "Tick: invalid time step " +
                    dt.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " — the tick ran with dt = 0."));
                dt = 0f;
            }
            _time += dt;
            _dt = dt;

            // новый кадр — новый бюджет и обнулённые накопители
            _tickInstrLeft = TickInstructionBudget;
            _raiseDeferWarned = false;
            _tickedSinceLoad = true;
            _tick = default;
            if (EnableProfiling)
                for (int i = 0; i < _trigStats.Length; i++) _trigStats[i].InstructionsThisTick = 0;

            // просроченные таймеры
            while (_timerCount > 0 && _timerTime[0] <= _time)
            {
                long packed = PopTimer();
                var f = _fibers.ResolvePacked(packed);
                if (f != null && f.State == FiberState.Sleeping)
                {
                    f.State = FiberState.Ready;
                    _runQueue.Enqueue(packed);
                }
            }

            // «wait until» — по одной проверке за тик
            for (int i = 0; i < _nextTick.Count; i++)
            {
                var f = _fibers.ResolvePacked(_nextTick[i]);
                if (f != null && f.State == FiberState.YieldedTick)
                {
                    f.State = FiberState.Ready;
                    _runQueue.Enqueue(_nextTick[i]);
                }
            }
            _nextTick.Clear();

            DrainRunQueue();

            // сборка идёт МЕЖДУ файберами (конец тика), поэтому корнями гарантированно
            // накрыт весь живой рантайм: _current здесь всегда null
            bool needSweep = (StringSweepThreshold > 0
                              && Strings.DynamicCount > Math.Max(StringSweepThreshold, _stringSweepFloor))
                          || (CollectionSweepThreshold > 0
                              && Collections.LiveCount > Math.Max(CollectionSweepThreshold, _collectionSweepFloor))
                          || (EntitySweepThreshold > 0
                              && Entities.LiveCount > Math.Max(EntitySweepThreshold, _entitySweepFloor));
            if (needSweep)
            {
                Collect();
                // Адаптивный порог: если ЖИВОГО после сборки больше порога (игра законно
                // держит тысячи коллекций — каждая структура это массив), следующая сборка
                // — когда объём удвоится, а не на каждом кадре. Пока живого меньше порога,
                // пол ниже порога и ни на что не влияет — поведение прежнее.
                _stringSweepFloor = Strings.DynamicCount * 2;
                _collectionSweepFloor = Collections.LiveCount * 2;
                _entitySweepFloor = Entities.LiveCount * 2;
            }
        }

        private int _stringSweepFloor;
        private int _collectionSweepFloor;
        private int _entitySweepFloor;

        /// <summary>Начать поднятие события: пишите аргументы и вызовите Commit.</summary>
        public RaiseScope Raise(int eventId)
        {
            _raiseArgCount = 0;
            return new RaiseScope(this, eventId);
        }

        // низкоуровневый путь для типизированных EventRef (Dsl.Hosting):
        // та же механика, что RaiseScope, но без промежуточной структуры
        internal void RaiseBegin() => _raiseArgCount = 0;
        internal void RaiseAdd(Variant v)
        {
            // буфер растёт: раньше 17-й аргумент давал IndexOutOfRangeException в код игры.
            // Уже созданные файберы держат КОПИИ аргументов, смена массива им не мешает.
            if (_raiseArgCount >= _raiseArgs.Length)
                Array.Resize(ref _raiseArgs, _raiseArgs.Length * 2);
            _raiseArgs[_raiseArgCount++] = v;
        }
        internal void RaiseCommit(int eventId) => CommitRaise(eventId);

        // ===================================================================
        // Архетипы: адресный подъём событий по (вид, id) + API «сборщика»
        // ===================================================================

        /// <summary>Резолв строкового id в плотный хэндл (один раз при загрузке контента). -1 — кода нет.</summary>
        public int ResolveArchetype(int kindId, string id)
        {
            if (_prog == null || (uint)kindId >= (uint)_prog.ArchetypeKinds.Length || id == null) return -1;
            return _prog.ArchetypeKinds[kindId].IdIndex.TryGetValue(id, out int i) ? i : -1;
        }

        public int ResolveArchetype(string kind, string id) =>
            _archKindByName.TryGetValue(kind, out int k) ? ResolveArchetype(k, id) : -1;

        // ----- для Dsl.Hosting.ArchetypeBaking (запекание без строковых ключей на каждое поле) -----

        internal int ArchKindIndex(string kind) =>
            _prog != null && kind != null && _archKindByName.TryGetValue(kind, out int k) ? k : -1;

        internal string[] ArchIds(int kindId) => _prog.ArchetypeKinds[kindId].Ids;

        /// <summary>Поле блока по (вид, индекс сущности): значение и readonly ли слот.</summary>
        internal bool TryReadArchField(int kindId, int arch, string field, out Variant value, out bool readOnly)
        {
            value = Variant.Nil;
            readOnly = false;
            if (_prog == null || (uint)kindId >= (uint)_archConsts.Length) return false;
            var row = _archConsts[kindId];
            if ((uint)arch >= (uint)row.Length) return false;
            var c = row[arch];
            for (int i = 0; i < c.Names.Length; i++)
            {
                if (!string.Equals(c.Names[i], field, StringComparison.Ordinal)) continue;
                int slot = c.Slots[i];
                value = _statics[slot];
                var ro = _prog.StaticReadOnly;
                readOnly = ro != null && (uint)slot < (uint)ro.Length && ro[slot];
                return true;
            }
            return false;
        }

        /// <summary>Есть ли у сущности (вид, id) скриптовый код. Для валидации манифеста контента.</summary>
        public bool HasArchetype(string kind, string id) => ResolveArchetype(kind, id) >= 0;

        /// <summary>Все id вида, для которых есть код (в порядке объявления). Для сверки покрытия.</summary>
        public void GetArchetypeIds(string kind, List<string> into)
        {
            into.Clear();
            if (_prog == null || !_archKindByName.TryGetValue(kind, out int k)) return;
            into.AddRange(_prog.ArchetypeKinds[k].Ids);
        }

        // ===================================================================
        // Константы контента: забрать рецепт, объявленный в блоке-архетипе
        // ===================================================================
        // Поле блока — обычный статик со стабильным ключом "a:вид:id.поле"
        // (CompiledProgram.StaticKeys). Ключи разбираются ОДИН раз при загрузке
        // программы, дальше чтение — две индексации и короткий линейный поиск
        // имени: полей у сущности единицы, строк и аллокаций на пути нет.

        private void BuildArchetypeConstIndex()
        {
            var kinds = _prog.ArchetypeKinds;
            var names = new List<string>[kinds.Length][];
            var slots = new List<int>[kinds.Length][];
            for (int i = 0; i < kinds.Length; i++)
            {
                names[i] = new List<string>[kinds[i].Ids.Length];
                slots[i] = new List<int>[kinds[i].Ids.Length];
            }

            var keys = _prog.StaticKeys;
            int n = keys == null ? 0 : Math.Min(keys.Length, _statics.Length);
            for (int i = 0; i < n; i++)
            {
                // Нужны только поля блоков-архетипов: "a:вид:id.поле" (у классов
                // "c:", у триггеров "t:"). Вид — идентификатор, двоеточий не
                // содержит; имя поля — идентификатор, точек не содержит; а вот id
                // может быть строковым литералом с чем угодно внутри. Поэтому
                // режем по ПЕРВОМУ ':' после "a:" и по ПОСЛЕДНЕЙ точке.
                var key = keys[i];
                if (key == null || !key.StartsWith("a:", StringComparison.Ordinal)) continue;
                int colon = key.IndexOf(':', 2);
                int dot = key.LastIndexOf('.');
                if (colon < 0 || dot <= colon + 1 || dot == key.Length - 1) continue;

                if (!_archKindByName.TryGetValue(key.Substring(2, colon - 2), out int k)) continue;
                int a = ResolveArchetype(k, key.Substring(colon + 1, dot - colon - 1));
                if (a < 0) continue;

                (names[k][a] ??= new List<string>()).Add(key.Substring(dot + 1));
                (slots[k][a] ??= new List<int>()).Add(i);
            }

            _archConsts = new ArchConsts[kinds.Length][];
            for (int k = 0; k < kinds.Length; k++)
            {
                _archConsts[k] = new ArchConsts[kinds[k].Ids.Length];
                for (int a = 0; a < _archConsts[k].Length; a++)
                    _archConsts[k][a] = names[k][a] == null
                        ? ArchConsts.Empty
                        : new ArchConsts { Names = names[k][a].ToArray(), Slots = slots[k][a].ToArray() };
            }
        }

        /// <summary>
        /// Значение «константы контента» — поля, объявленного в блоке-архетипе
        /// (<c>weapon sword { float damage = 12.0; }</c>). Читается из живых
        /// статиков, то есть уже с учётом мержа: побеждает поздний инициализатор
        /// патч-блока, ровно как это видят сами скрипты.
        /// false — нет такого вида, id или поля.
        /// Строку из результата распаковывает <see cref="ResolveString"/>,
        /// число — <c>value.AsInt</c> / <c>value.ToF()</c>.
        /// </summary>
        public bool TryGetArchetypeConst(string kind, string id, string field, out Variant value)
        {
            value = Variant.Nil;
            if (_prog == null || kind == null || field == null) return false;
            if (!_archKindByName.TryGetValue(kind, out int k)) return false;
            int a = ResolveArchetype(k, id);
            if (a < 0) return false;

            var c = _archConsts[k][a];
            for (int i = 0; i < c.Names.Length; i++)
            {
                if (!string.Equals(c.Names[i], field, StringComparison.Ordinal)) continue;
                value = _statics[c.Slots[i]];
                return true;
            }
            return false;
        }

        /// <summary>
        /// Имена всех констант, объявленных у сущности (вид, id), в порядке
        /// объявления. Нужно там, где набор полей ОТКРЫТ и хосту неизвестен
        /// принципиально: атрибут сам решает, в какие слои вкладывается, и может
        /// вложиться в тот, о котором кор никогда не слышал. Без перечисления
        /// такой рецепт нечем прочитать.
        /// </summary>
        public void GetArchetypeConsts(string kind, string id, List<string> into)
        {
            into.Clear();
            if (_prog == null || kind == null) return;
            if (!_archKindByName.TryGetValue(kind, out int k)) return;
            int a = ResolveArchetype(k, id);
            if (a < 0) return;
            into.AddRange(_archConsts[k][a].Names);
        }

        /// <summary>
        /// Объявил ли эту константу сам блок, или она пришла из дефолта вида.
        /// Симметрично ImplementsEvent: перечисление отдаёт ИТОГОВЫЙ набор полей,
        /// а игре иногда важно знать, тронул ли его модер (сверка покрытия,
        /// «этот меч кастомизирован»).
        /// </summary>
        public bool ImplementsConst(string kind, string id, string field)
        {
            if (_prog == null || kind == null || field == null) return false;
            if (!_archKindByName.TryGetValue(kind, out int k)) return false;
            int a = ResolveArchetype(k, id);
            if (a < 0) return false;

            var c = _archConsts[k][a];
            var declared = _prog.StaticDeclared;
            for (int i = 0; i < c.Names.Length; i++)
            {
                if (!string.Equals(c.Names[i], field, StringComparison.Ordinal)) continue;
                int slot = c.Slots[i];
                return declared != null && (uint)slot < (uint)declared.Length && declared[slot];
            }
            return false;
        }

        // ===================================================================
        // Структуры: прочитать значение, собранное скриптом
        // ===================================================================
        // Значение структуры — массив Variant, в нулевом слоте лежит id типа,
        // поля начинаются с первого. Отсюда самоидентификация: игра получает из
        // TryGetArchetypeConst обычный Variant и по нему узнаёт, чьи это поля.

        private bool TryOpenStruct(Variant value, out HostStructInfo info, out int arrayId)
        {
            info = null;
            arrayId = -1;
            if (value.Type != VariantType.Array) return false;
            if (Collections.Len(value) < 1) return false;

            var head = Collections.Get(value, Variant.Int(0));
            if (head.Type != VariantType.Int) return false;
            if (!Host.TryGetStructById(head.AsInt, out info)) return false;
            arrayId = value.CollId;
            return true;
        }

        /// <summary>Имя структуры, если это её значение. null — не структура.</summary>
        public string GetStructTypeName(Variant value)
            => TryOpenStruct(value, out var info, out _) ? info.Name : null;

        /// <summary>
        /// Поле структуры по имени. false — значение не структура либо такого
        /// поля у её типа нет.
        /// </summary>
        public bool TryGetStructField(Variant value, string field, out Variant fieldValue)
        {
            fieldValue = Variant.Nil;
            if (field == null || !TryOpenStruct(value, out var info, out _)) return false;
            if (!info.TryGetField(field, out var f)) return false;
            fieldValue = Collections.Get(value, Variant.Int(f.Index + 1)); // слот 0 — id типа
            return true;
        }

        /// <summary>Имена полей структуры в порядке объявления хостом.</summary>
        public void GetStructFields(Variant value, List<string> into)
        {
            into.Clear();
            if (!TryOpenStruct(value, out var info, out _)) return;
            foreach (var f in info.Fields) into.Add(f.Name);
        }

        /// <summary>
        /// Собрать C#-значение из структуры — через фабрику, заданную в
        /// host.Struct&lt;T&gt;(...).Build(...). Без фабрики бросает: поля всё равно
        /// доступны через TryGetStructField.
        /// </summary>
        public T ReadStruct<T>(Variant value)
        {
            if (!TryOpenStruct(value, out var info, out _))
                throw new InvalidOperationException(
                    Loc.T(Language, $"Значение не является структурой (ожидалась {typeof(T).Name}).",
                        $"The value is not a struct (expected {typeof(T).Name})."));

            var factory = Host.StructFactory(info.Id) as Func<StructValue, T>;
            if (factory == null)
                throw new InvalidOperationException(
                    Loc.T(Language, $"У структуры '{info.Name}' нет фабрики C#-значения. Добавьте " +
                    $"host.Struct<{typeof(T).Name}>(...).Build(v => ...) — или читайте поля " +
                    "по одному через engine.TryGetStructField.",
                        $"Struct '{info.Name}' has no C# value factory. Add " +
                        $"host.Struct<{typeof(T).Name}>(...).Build(v => ...) — or read the fields " +
                        "one by one via engine.TryGetStructField."));

            return factory(new StructValue(info, value, this));
        }

        // ----- IHostContext: доступ к структурам по индексу поля ------------
        // Через это работает передача структур в хостовые методы: слой Hosting
        // не знает ни про CollectionStore, ни про нулевой слот с id типа.

        /// <summary>Id типа структуры или -1, если значение структурой не является.</summary>
        public int StructIdOf(Variant value)
            => TryOpenStruct(value, out var info, out _) ? info.Id : -1;

        /// <summary>Поле по индексу объявления.</summary>
        public Variant StructGet(Variant value, int fieldIndex)
        {
            if (!TryOpenStruct(value, out var info, out _))
                throw new ScriptError(T("Значение не является структурой.", "The value is not a struct."));
            if ((uint)fieldIndex >= (uint)info.Fields.Count)
                throw new ScriptError(
                    T($"У структуры '{info.Name}' нет поля с индексом {fieldIndex} " +
                    $"(полей: {info.Fields.Count}).",
                        $"Struct '{info.Name}' has no field with index {fieldIndex} " +
                        $"(fields: {info.Fields.Count})."));
            return Collections.Get(value, Variant.Int(fieldIndex + 1));
        }

        /// <summary>
        /// Пустое значение структуры: слот типа уже заполнен, поля — Nil.
        /// Заполняйте StructSet сразу же, до возврата в скрипт: значения структур
        /// неизменяемы, и менять то, что скрипт уже держит, нельзя.
        /// </summary>
        public Variant StructNew(int structId, int fieldCount)
        {
            if (!Host.TryGetStructById(structId, out var info))
                throw new ScriptError(T($"Структура #{structId} не зарегистрирована.", $"Struct #{structId} is not registered."));
            if (fieldCount != info.Fields.Count)
                throw new ScriptError(
                    T($"Структура '{info.Name}': полей {info.Fields.Count}, передано {fieldCount}.",
                        $"Struct '{info.Name}': {info.Fields.Count} fields, {fieldCount} given."));

            var v = Collections.NewArray(fieldCount + 1);
            Collections.Set(v, Variant.Int(0), Variant.Int(structId));
            return v;
        }

        /// <summary>Записать поле собираемого значения (см. StructNew).</summary>
        public void StructSet(Variant value, int fieldIndex, Variant fieldValue)
        {
            if (!TryOpenStruct(value, out var info, out _))
                throw new ScriptError(T("Значение не является структурой.", "The value is not a struct."));
            if ((uint)fieldIndex >= (uint)info.Fields.Count)
                throw new ScriptError(
                    T($"У структуры '{info.Name}' нет поля с индексом {fieldIndex} " +
                    $"(полей: {info.Fields.Count}).",
                        $"Struct '{info.Name}' has no field with index {fieldIndex} " +
                        $"(fields: {info.Fields.Count})."));
            Collections.Set(value, Variant.Int(fieldIndex + 1), fieldValue);
        }

        // ===================================================================
        // Интроспекция: пройтись по тому, что модеры описали в DSL
        // ===================================================================
        // Хост объявляет ВИДЫ и их события (шаблон для заполнения), DSL создаёт
        // сущности этого вида и реализует события. Эти геттеры позволяют игре на
        // старте обойти всё описанное, не зная заранее ни имён видов, ни id.

        /// <summary>Все виды архетипов, объявленные хостом (spell/item/game_mode/...).</summary>
        public void GetArchetypeKinds(List<string> into)
        {
            into.Clear();
            if (_prog == null) return;
            foreach (var k in _prog.ArchetypeKinds) into.Add(k.Name);
        }

        /// <summary>Имена событий вида в порядке объявления хостом (localEventId — индекс в списке).</summary>
        public void GetArchetypeEvents(string kind, List<string> into)
        {
            into.Clear();
            if (_prog == null || !_archKindByName.TryGetValue(kind, out int k)) return;
            into.AddRange(_prog.ArchetypeKinds[k].EventNames);
        }

        /// <summary>Реализовано ли конкретное событие у сущности (вид, id) хоть в одном блоке.</summary>
        public bool ImplementsEvent(string kind, string id, string eventName)
        {
            if (_prog == null || !_archKindByName.TryGetValue(kind, out int k)) return false;
            var kr = _prog.ArchetypeKinds[k];
            int arch = ResolveArchetype(k, id);
            if (arch < 0) return false;
            for (int e = 0; e < kr.EventCount; e++)
                if (kr.EventNames[e] == eventName)
                    return kr.Handlers[arch][e].Func != -1;
            return false;
        }

        /// <summary>Имена событий, реально реализованных у сущности (вид, id). Для проверки покрытия шаблона.</summary>
        public void GetImplementedEvents(string kind, string id, List<string> into)
        {
            into.Clear();
            if (_prog == null || !_archKindByName.TryGetValue(kind, out int k)) return;
            var kr = _prog.ArchetypeKinds[k];
            int arch = ResolveArchetype(k, id);
            if (arch < 0) return;
            for (int e = 0; e < kr.EventCount; e++)
                if (kr.Handlers[arch][e].Func != -1)
                    into.Add(kr.EventNames[e]);
        }

        /// <summary>
        /// Адресный подъём: выполняется обработчик ровно ОДНОГО блока (вид, id),
        /// если тот объявлен и его модуль включён; иначе тишина. Семантика та же,
        /// что у событий: немедленно, до первой приостановки.
        /// </summary>
        internal void RaiseCommitArch(int kindId, int archetype, int localEventId)
        {
            if (_prog == null || (uint)kindId >= (uint)_prog.ArchetypeKinds.Length) return;
            var kr = _prog.ArchetypeKinds[kindId];
            _tick.EventsRaisedThisTick++;
            if ((uint)archetype >= (uint)kr.Handlers.Length || (uint)localEventId >= (uint)kr.EventCount)
            {
                if (_current == null) DrainRunQueue();
                return;
            }
            var h = kr.Handlers[archetype][localEventId];
            if (h.Func < 0 || !_moduleEnabled[h.ModuleIndex])
            {
                if (_current == null) DrainRunQueue();
                return;
            }

            // та же двухфазность, что в CommitRaise: аргументы копируются в файбер
            // до запуска (вложенные Raise из хостовых методов безопасны)
            int start = _pendingHandlers.Count;
            var f = CreateFiber(h.Func, _raiseArgs, 0, _raiseArgCount, -1);
            f.Synchronous = IsModuleSync(h.ModuleIndex);
            _pendingHandlers.Add(FiberPool.Pack(f));
            _tick.HandlerInvocationsThisTick++;
            int end = _pendingHandlers.Count;
            for (int i = start; i < end; i++)
            {
                var pf = _fibers.ResolvePacked(_pendingHandlers[i]);
                if (pf != null && pf.State == FiberState.Ready)
                    RunHandlerNow(pf);
            }
            _pendingHandlers.RemoveRange(start, end - start);

            if (_current == null) DrainRunQueue();
        }

        public struct RaiseScope
        {
            private readonly ScriptEngine _e;
            private readonly int _eventId;

            internal RaiseScope(ScriptEngine e, int eventId)
            {
                _e = e;
                _eventId = eventId;
            }

            public RaiseScope AddInt(int v) { _e.RaiseAdd(Variant.Int(v)); return this; }
            public RaiseScope AddFloat(float v) { _e.RaiseAdd(Variant.Float(v)); return this; }
            public RaiseScope AddBool(bool v) { _e.RaiseAdd(Variant.Bool(v)); return this; }
            public RaiseScope AddStr(string v) { _e.RaiseAdd(v == null ? Variant.Nil : Variant.Str(_e.Strings.Intern(v))); return this; }
            public RaiseScope AddEntity(object o) { _e.RaiseAdd(_e.Entities.Register(o)); return this; }
            public RaiseScope AddEnum(int enumTypeId, int value) { _e.RaiseAdd(Variant.Enum(enumTypeId, value)); return this; }
            public RaiseScope AddVariant(Variant v) { _e.RaiseAdd(v); return this; }

            /// <summary>Запустить обработчики немедленно (до их первой приостановки).</summary>
            public void Commit() => _e.CommitRaise(_eventId);
        }

        /// <summary>
        /// ЕСТЬ ЛИ У СОБЫТИЯ ОБРАБОТЧИКИ (RPG, ревью 2026-10-18, VM-07): глобальные или в listener. Значение меняется
        /// только с LoadProgram. Нужно хосту, чтобы не собирать аргументы события, которое никто не слушает:
        /// писатели аргументов (регистрация сущностей, интернирование строк) работают ДО раннего выхода.
        /// Включённость триггеров и модулей не учитывается — ответ «могут быть», а не «будут вызваны».
        /// </summary>
        public bool HasHandlers(int eventId)
        {
            if (_prog == null || (uint)eventId >= (uint)_prog.EventHandlers.Length) return false;

            return _prog.EventHandlers[eventId].Length > 0
                   || (_prog.EventHasListenerHandlers.Length > eventId && _prog.EventHasListenerHandlers[eventId]);
        }

        /// <summary>Поднять событие без аргументов — путь «обработчиков нет» (VM-07): тот же учёт и дренаж очереди.</summary>
        internal void RaiseEmpty(int eventId)
        {
            _raiseArgCount = 0;
            CommitRaise(eventId);
        }

        private void CommitRaise(int eventId)
        {
            if (_prog == null) return;
            if ((uint)eventId >= (uint)_prog.EventHandlers.Length) return;
            _tick.EventsRaisedThisTick++;
            var handlers = _prog.EventHandlers[eventId];
            bool hasListeners = _prog.EventHasListenerHandlers.Length > eventId
                                && _prog.EventHasListenerHandlers[eventId];
            if (handlers.Length == 0 && !hasListeners)
            {
                if (_current == null) DrainRunQueue();
                return;
            }

            // фаза 1: копируем аргументы во все файберы-обработчики
            // (после этого _raiseArgs свободен — вложенные Raise из хостовых методов безопасны)
            int start = _pendingHandlers.Count;
            for (int i = 0; i < handlers.Length; i++)
            {
                var h = handlers[i];
                var trig = _prog.Triggers[h.TriggerId];
                if (!_triggerEnabled[h.TriggerId]) continue;
                if (!_moduleEnabled[trig.ModuleIndex]) continue;

                var f = CreateFiber(h.FuncIndex, _raiseArgs, 0, _raiseArgCount, h.TriggerId);
                f.Synchronous = IsModuleSync(trig.ModuleIndex);
                _pendingHandlers.Add(FiberPool.Pack(f));

                _tick.HandlerInvocationsThisTick++;
                var ts = _trigStats[h.TriggerId];
                ts.TimesFired++;
                ts.FibersSpawned++;
                ts.LastFiredTime = _time;
            }
            // подписки listener: субъект — ПЕРВЫЙ аргумент-сущность события.
            // Создаём файберы здесь же (фаза 1): аргументы копируются до запуска,
            // а обработчики могут attach/detach — идём по снапшоту списка.
            if (_prog.EventHasListenerHandlers.Length > eventId && _prog.EventHasListenerHandlers[eventId]
                && _raiseArgCount > 0 && _raiseArgs[0].Type == VariantType.Entity
                && _subsByEntity.TryGetValue(PackEntity(_raiseArgs[0]), out var subs))
            {
                var snap = RentSubScratch(subs);
                try
                {
                    for (int si = 0; si < snap.Count; si++)
                    {
                        var att = _attachments[snap[si]];
                        if (!att.Active || att.Finalizing) continue;
                        var linfo = _prog.Listeners[att.ListenerId];
                        if (!_moduleEnabled[linfo.ModuleIndex]) continue;
                        int func = _prog.ListenerHandlerFunc[att.ListenerId][eventId];
                        if (func < 0) continue;

                        var lf = CreateAttachedFiber(func, att, _raiseArgs, 0, _raiseArgCount);
                        lf.Synchronous = IsModuleSync(linfo.ModuleIndex);
                        _pendingHandlers.Add(FiberPool.Pack(lf));
                        _tick.HandlerInvocationsThisTick++;
                    }
                }
                finally { ReturnSubScratch(snap); }
            }

            int end = _pendingHandlers.Count;

            // фаза 2: запускаем в детерминированном порядке (уважая бюджет тика)
            for (int i = start; i < end; i++)
            {
                var f = _fibers.ResolvePacked(_pendingHandlers[i]);
                if (f != null && f.State == FiberState.Ready)
                    RunHandlerNow(f);
            }
            _pendingHandlers.RemoveRange(start, end - start);

            // очередь спавнов дренируем только на верхнем уровне: при вложенном
            // Raise (хостовый метод посреди файбера) заспавненное внешним файбером
            // должно стартовать после ЕГО приостановки, а не сейчас
            if (_current == null) DrainRunQueue();
        }

        private void DrainRunQueue()
        {
            // крутим очередь, пока есть и работа, и бюджет; недоделанное
            // (в т.ч. перенесённые из-за бюджета файберы) остаётся до следующего Tick
            while (_runQueue.Count > 0 && _tickInstrLeft > 0)
            {
                var f = _fibers.ResolvePacked(_runQueue.Dequeue());
                if (f == null || f.State != FiberState.Ready) continue;
                RunFiberNow(f);
            }
            // хвост — холодный путь отдельным методом: DrainRunQueue зовётся из
            // каждого Raise и должен оставаться маленьким
            if (_runQueue.Count > 0) DrainAfterBudget();
        }

        /// <summary>
        /// Бюджет кончился: кооперативные ждут следующего тика в прежнем порядке,
        /// а синхронные (action Do синхронного триггера) бюджету не подчиняются —
        /// их дорабатываем сейчас. Новые синхронные, поставленные по ходу,
        /// подберёт следующий проход.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void DrainAfterBudget()
        {
            bool ranSync = true;
            while (ranSync && _runQueue.Count > 0)
            {
                ranSync = false;
                int n = _runQueue.Count;
                for (int i = 0; i < n; i++)
                {
                    long packed = _runQueue.Dequeue();
                    var f = _fibers.ResolvePacked(packed);
                    if (f == null || f.State != FiberState.Ready) continue;
                    if (f.Synchronous) { RunFiberNow(f); ranSync = true; }
                    else _runQueue.Enqueue(packed);
                }
            }
            if (_runQueue.Count > 0) _tick.BudgetExhaustedThisTick = true;
        }

        /// <param name="synchronous">
        /// Файбер запущен синхронно — обработчик Raise или OnSubscribe (RPG, ревью 2026-10-18, VM-03). Хост читает
        /// его результат СРАЗУ после Raise (черновики SkillGain, SpellCast, ImprintContext…), поэтому откладывать
        /// его целиком или резать остатком бюджета тика нельзя: хост прочитал бы недособранный черновик, а хвост
        /// обработчика дописал бы поля в черновик чужого события. Такой файбер получает полный слайс
        /// MaxInstructionsPerFiberRun в счёт бюджета тика (уходящего в минус); от бесконечного цикла по-прежнему
        /// страхуют слайс и StuckInstructionLimit.
        /// </param>
        private void RunFiberNow(Fiber f, bool synchronous = false)
        {
            // если бюджета тика уже нет — не запускаем, откладываем на след. тик.
            // Синхронный файбер не откладывается: модуль обещает исполнение целиком
            // в момент Raise, а отложенный обработчик хост увидел бы «потом»
            // synchronous: обработчик Raise/OnSubscribe при RaiseRunsToCompletion — тоже не откладывается
            if (_tickInstrLeft <= 0 && !synchronous && !f.Synchronous)
            {
                RequeueReady(f);
                _tick.FibersDeferredThisTick++;
                return;
            }


            // рекурсия через хост: дальше — переполнение нативного стека и смерть процесса
            if (_runDepth >= MaxNestedRunDepth)
            {
                RefuseNestedRun(f);
                return;
            }

            // синхронному — полный слайс независимо от остатка тика: кооперативный
            // переносится на следующий тик, синхронный разрезать нельзя
            int cap = (int)Math.Min(MaxInstructionsPerFiberRun, _tickInstrLeft);
            if (synchronous || f.Synchronous) cap = MaxInstructionsPerFiberRun;

            // Raise может прийти из хостового метода ПОСРЕДИ исполнения другого
            // файбера — сохраняем и восстанавливаем текущий, иначе Kill(self)
            // внешнего файбера перестанет распознаваться и живой файбер уйдёт в пул.
            var prev = _current;
            var prevEngine = _executing;
            _current = f;
            _executing = this;
            f.State = FiberState.Running;
            RunResult r;
            _runDepth++;
            try { r = _vm.Run(f, cap); }
            finally { _runDepth--; _current = prev; _executing = prevEngine; }

            int executed = _vm.LastInstructionCount;
            _tickInstrLeft -= executed;
            _tick.InstructionsThisTick += executed;
            f.InstrSinceYield += executed; // сбросится на кооперативной точке (Waited/Yielded)
            if (EnableProfiling && (uint)f.TriggerId < (uint)_trigStats.Length)
            {
                _trigStats[f.TriggerId].InstructionsThisTick += executed;
                _trigStats[f.TriggerId].InstructionsTotal += executed;
            }

            if (f.KillRequested)
            {
                _fibers.Return(f);
                return;
            }

            // Completed — почти всегда: сравнение с ним первым, флаг файбера читается
            // только на редком пути
            if (r != RunResult.Completed && r != RunResult.Errored && f.Synchronous)
            {
                KillUnfinishedSync(f, r);
                return;
            }

            switch (r)
            {
                case RunResult.Completed:
                    _tick.FibersCompletedThisTick++;
                    _fibers.Return(f);
                    break;

                case RunResult.Errored:
                    _tick.FibersErroredThisTick++;
                    _fibers.Return(f);
                    break;

                case RunResult.Waited:
                    f.BudgetHits = 0; // кооперативная приостановка — не вечный цикл
                    f.InstrSinceYield = 0;
                    f.State = FiberState.Sleeping;
                    f.WakeTime = _time + Math.Max(0f, f.PendingWaitSeconds);
                    PushTimer(f.WakeTime, FiberPool.Pack(f));
                    break;

                case RunResult.Yielded:
                    f.BudgetHits = 0;
                    f.InstrSinceYield = 0;
                    f.State = FiberState.YieldedTick;
                    _nextTick.Add(FiberPool.Pack(f));
                    break;

                case RunResult.OutOfBudget:
                    HandleOutOfBudget(f);
                    break;
            }
        }

        private bool[] _moduleSync = Array.Empty<bool>();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool IsModuleSync(int moduleIndex) =>
            (uint)moduleIndex < (uint)_moduleSync.Length && _moduleSync[moduleIndex];

        /// <summary>
        /// Запуск обработчика из Raise. Отличие от RunFiberNow — только
        /// предупреждение: кооперативный обработчик, отложенный бюджетом, не
        /// исполнится «немедленно», как обещает Raise, а хост об этом иначе не узнает.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void RunHandlerNow(Fiber f)
        {
            // RaiseRunsToCompletion: обработчик исполняется сразу и целиком в любом модуле — полный слайс
            // в счёт бюджета тика, без откладывания и без предупреждения.
            if (RaiseRunsToCompletion) { RunFiberNow(f, synchronous: true); return; }
            if (_tickInstrLeft <= 0 && !f.Synchronous && !_raiseDeferWarned) WarnRaiseDeferred();
            RunFiberNow(f);
        }

        // холодный путь вынесен: строка с интерполяцией раздувала тело и мешала инлайну
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void WarnRaiseDeferred()
        {
            _raiseDeferWarned = true;
            OnWarn?.Invoke(
                T($"Raise: бюджет инструкций тика ({TickInstructionBudget}) исчерпан — обработчики событий " +
                "отложены до следующего Tick и не исполнены в момент Raise." +
                (_tickedSinceLoad ? "" : " Tick ни разу не вызывался после LoadProgram: бюджет пополняется только в Tick.") +
                " Вызывайте Tick на каждом шаге или поднимите TickInstructionBudget.",
                    $"Raise: the tick instruction budget ({TickInstructionBudget}) is exhausted — event handlers " +
                    "are deferred to the next Tick and did not run at the moment of Raise." +
                    (_tickedSinceLoad ? "" : " Tick has never been called since LoadProgram: the budget is refilled only in Tick.") +
                    " Call Tick on every step or raise TickInstructionBudget."));
        }

        private bool _raiseDeferWarned;
        private bool _tickedSinceLoad;

        /// <summary>
        /// Синхронный файбер не дошёл до конца за один запуск: упёрся в слайс
        /// инструкций или дошёл до wait (через функцию кооперативного модуля —
        /// прямой wait ловит компилятор). Продолжить его «потом» значило бы
        /// нарушить обещание модуля, поэтому он гасится с внятной ошибкой.
        /// </summary>
        private void KillUnfinishedSync(Fiber f, RunResult r)
        {
            string why = T(r == RunResult.OutOfBudget
                ? $"синхронный обработчик не уложился в {MaxInstructionsPerFiberRun} инструкций " +
                  "(MaxInstructionsPerFiberRun) за один запуск — похоже на бесконечный цикл"
                : "синхронный обработчик дошёл до wait/yield (через функцию кооперативного модуля) — " +
                  "в синхронном модуле обработчик исполняется целиком, ожидание невозможно",
                r == RunResult.OutOfBudget
                ? $"the synchronous handler did not fit into {MaxInstructionsPerFiberRun} instructions " +
                "(MaxInstructionsPerFiberRun) in one run — looks like an infinite loop"
                : "the synchronous handler reached wait/yield (through a function of a cooperative module) — " +
                "in a synchronous module a handler runs to completion, waiting is impossible");
            int trig = f.TriggerId;
            _tick.FibersKilledThisTick++;
            ReportFiberError(f, T(why + "; остаток обработчика не выполнен.", why + "; the rest of the handler did not run."));
            _fibers.Return(f);
            if (r == RunResult.OutOfBudget) OnBudgetExceeded?.Invoke(trig);
        }

        private void RefuseNestedRun(Fiber f)
        {
            string name = "?";
            if (f.FrameCount > 0 && _prog != null)
            {
                int fn = f.Frames[0].Func;
                if ((uint)fn < (uint)_prog.Functions.Length) name = _prog.Functions[fn].Name;
            }
            if ((uint)f.TriggerId < (uint)_trigStats.Length)
            {
                _trigStats[f.TriggerId].ErrorCount++;
                _trigStats[f.TriggerId].LastError = T("отклонён: рекурсия событий через хост", "rejected: event recursion through the host");
            }
            _tick.FibersErroredThisTick++;
            _fibers.Return(f);
            OnError?.Invoke(
                T($"Обработчик '{name}' не запущен: вложенность запусков достигла {MaxNestedRunDepth}. " +
                "Похоже на рекурсию событий: обработчик вызывает метод игры, который снова поднимает " +
                "событие, ведущее в этот же обработчик (например, OnDamage наносит урон). " +
                "Разорвите цикл флагом-стражем или отложите действие через spawn/wait.",
                    $"Handler '{name}' was not started: run nesting reached {MaxNestedRunDepth}. " +
                    "Looks like event recursion: the handler calls a game method that raises again " +
                    "the event leading to this same handler (e.g. OnDamage deals damage). " +
                    "Break the cycle with a guard flag or defer the action via spawn/wait."));
        }

        private void RequeueReady(Fiber f)
        {
            f.State = FiberState.Ready;
            _runQueue.Enqueue(FiberPool.Pack(f));
        }

        private void HandleOutOfBudget(Fiber f)
        {
            f.BudgetHits++;

            // залипший цикл: много инструкций подряд БЕЗ единой кооперативной
            // точки — убиваем немедленно, не дожидаясь BudgetKillThreshold тиков
            // (иначе такой файбер жёг бы весь бюджет каждого кадра, вешая сервер)
            bool stuck = f.InstrSinceYield >= StuckInstructionLimit;

            bool kill = stuck
                     || Policy == BudgetPolicy.KillImmediately
                     || (Policy == BudgetPolicy.CarryOverThenKill && f.BudgetHits >= BudgetKillThreshold);

            if (kill)
            {
                int trig = f.TriggerId;
                if ((uint)trig < (uint)_trigStats.Length)
                {
                    _trigStats[trig].ErrorCount++;
                    _trigStats[trig].LastError = T("убит бюджетом (вероятно, цикл без wait)", "killed by the budget (probably a loop without wait)");
                }
                _tick.FibersKilledThisTick++;
                _fibers.Return(f);
                if (stuck)
                    OnError?.Invoke(T($"Файбер убит: цикл без ожидания — {f.InstrSinceYield} инструкций " +
                                    "без единого wait/wait until (бесконечный while без эффективной паузы). " +
                                    "Добавьте wait в тело цикла или убедитесь, что условие wait until может стать ложным.",
                        $"Fiber killed: loop without waiting — {f.InstrSinceYield} instructions " +
                        "without a single wait/wait until (an infinite while without an effective pause). " +
                        "Add wait to the loop body or make sure the wait until condition can become false."));
                else
                    OnError?.Invoke(T($"Файбер убит: превышен бюджет инструкций {f.BudgetHits} тиков подряд " +
                                    "(похоже на бесконечный цикл без wait).",
                        $"Fiber killed: the instruction budget was exceeded {f.BudgetHits} ticks in a row " +
                        "(looks like an infinite loop without wait)."));
                OnBudgetExceeded?.Invoke(trig);
            }
            else
            {
                RequeueReady(f);
                _tick.FibersDeferredThisTick++;
            }
        }

        // ===================================================================
        // Создание файберов
        // ===================================================================

        private Fiber CreateFiber(int funcIndex, Variant[] args, int argBase, int argc, int triggerId)
        {
            var f = _fibers.Rent();
            f.TriggerId = triggerId;

            var chunk = _prog.Functions[funcIndex];
            f.EnsureStack(chunk.LocalCount + 16);
            for (int i = 0; i < argc; i++) f.Stack[i] = args[argBase + i];
            for (int i = argc; i < chunk.LocalCount; i++) f.Stack[i] = Variant.Nil;
            f.Sp = chunk.LocalCount;
            f.PushFrame(funcIndex, 0);
            return f;
        }

        /// <summary>Вызывается VM на op Spawn: файбер стартует после текущего.</summary>
        internal Variant SpawnFiber(int funcIndex, Variant[] stack, int argBase, int argc, int triggerId)
        {
            // защита от спавн-бомбы: сверх лимита за тик — не создаём (бережём и память)
            if (_tick.FibersStartedThisTick >= MaxFibersStartedPerTick)
            {
                _tick.SpawnsDroppedThisTick++;
                if (_tick.SpawnsDroppedThisTick == 1) // предупреждаем один раз за тик
                    OnWarn?.Invoke(T($"Лимит спавнов за тик ({MaxFibersStartedPerTick}) исчерпан — часть spawn проигнорирована.",
                        $"The per-tick spawn limit ({MaxFibersStartedPerTick}) is exhausted — some spawns were ignored."));
                return Variant.Nil;
            }
            _tick.FibersStartedThisTick++;

            var f = CreateFiber(funcIndex, stack, argBase, argc, triggerId);
            // spawn из обработчика listener наследует контекст подписки:
            // заспавненный файбер видит self и поля, а detach убьёт и его
            var cur = _current;
            if (cur != null && cur.AttachIndex >= 0)
            {
                f.AttachIndex = cur.AttachIndex;
                f.AttachFields = cur.AttachFields;
                f.AttachSelf = cur.AttachSelf;
            }
            if ((uint)triggerId < (uint)_trigStats.Length) _trigStats[triggerId].FibersSpawned++;
            _runQueue.Enqueue(FiberPool.Pack(f));
            return f.Handle;
        }

        // ===================================================================
        // Engine.* — встроенные операции
        // ===================================================================

        internal Variant ExecEngineOp(EngineOp op, Fiber self, int argBase, int argc)
        {
            var stack = self.Stack;
            Variant Arg(int i) => stack[argBase + i];

            // встроенный Math — чистые функции без состояния движка; его операции
            // стоят в конце EngineOp, начиная с MathMin
            if (op >= EngineOp.MathMin) return MathOps.Exec(op, stack, argBase);

            switch (op)
            {
                case EngineOp.EnableTrigger:
                {
                    int id = Arg(0).AsInt;
                    if ((uint)id < (uint)_triggerEnabled.Length) _triggerEnabled[id] = true;
                    return Variant.Nil;
                }
                case EngineOp.DisableTrigger:
                {
                    int id = Arg(0).AsInt;
                    if ((uint)id < (uint)_triggerEnabled.Length) _triggerEnabled[id] = false;
                    return Variant.Nil;
                }
                case EngineOp.IsTriggerEnabled:
                {
                    int id = Arg(0).AsInt;
                    return Variant.Bool((uint)id < (uint)_triggerEnabled.Length && _triggerEnabled[id]);
                }
                case EngineOp.ActivateTrigger:
                {
                    int id = Arg(0).AsInt;
                    return ActivateTrigger(id);
                }

                case EngineOp.Kill:
                    KillFiberHandle(Arg(0));
                    return Variant.Nil;

                case EngineOp.IsAlive:
                    return Variant.Bool(_fibers.ResolveHandle(Arg(0)) != null);

                case EngineOp.KillAll:
                {
                    int id = Arg(0).AsInt;
                    KillTriggerFibers(id);
                    return Variant.Nil;
                }

                case EngineOp.EnableModule:
                case EngineOp.DisableModule:
                {
                    var name = ResolveString(Arg(0));
                    if (name != null && _moduleIndex.TryGetValue(name, out int mi))
                        _moduleEnabled[mi] = op == EngineOp.EnableModule;
                    else
                        OnWarn?.Invoke(T($"Engine: модуль '{name}' не загружен.", $"Engine: module '{name}' is not loaded."));
                    return Variant.Nil;
                }
                case EngineOp.IsModuleEnabled:
                {
                    var name = ResolveString(Arg(0));
                    return Variant.Bool(name != null && _moduleIndex.TryGetValue(name, out int mi) && _moduleEnabled[mi]);
                }
                case EngineOp.IsModuleLoaded:
                {
                    var name = ResolveString(Arg(0));
                    return Variant.Bool(name != null && _moduleIndex.ContainsKey(name));
                }

                case EngineOp.Time: return Variant.Float((float)_time);
                case EngineOp.DeltaTime: return Variant.Float(_dt);

                case EngineOp.Log: OnLog?.Invoke(ResolveString(Arg(0))); return Variant.Nil;
                case EngineOp.Warn: OnWarn?.Invoke(ResolveString(Arg(0))); return Variant.Nil;
                case EngineOp.Error: OnError?.Invoke(ResolveString(Arg(0))); return Variant.Nil;

                case EngineOp.IsValid:
                    return Variant.Bool(Entities.IsValid(Arg(0)));

                case EngineOp.Attach:
                    return AttachListener(Arg(0).AsInt, Arg(1));

                case EngineOp.Detach:
                {
                    var a = ResolveSub(Arg(0));
                    if (a != null) DetachCore(a);
                    return Variant.Nil;
                }

                case EngineOp.DetachAll:
                    DetachAllFor(Arg(0).AsInt, Arg(1));
                    return Variant.Nil;

                case EngineOp.IsSubscribed:
                    return Variant.Bool(ResolveSub(Arg(0)) != null);

                case EngineOp.TriggerExists:
                {
                    var name = ResolveString(Arg(0));
                    return Variant.Bool(name != null && _prog.TriggerIdByName.ContainsKey(name));
                }
                case EngineOp.ClassExists:
                {
                    var name = ResolveString(Arg(0));
                    return Variant.Bool(name != null && _prog.ClassNames.Contains(name));
                }

                default:
                    throw new ScriptError(T($"Неизвестная операция Engine: {op}.", $"Unknown Engine operation: {op}."));
            }
        }

        /// <summary>Запустить action Do триггера отдельным файбером (или Nil, если нельзя).</summary>
        public Variant ActivateTrigger(int triggerId)
        {
            if (_prog == null || (uint)triggerId >= (uint)_prog.Triggers.Length) return Variant.Nil;
            if (!_triggerEnabled[triggerId]) return Variant.Nil; // выключен — активация игнорируется
            var info = _prog.Triggers[triggerId];
            if (!_moduleEnabled[info.ModuleIndex]) return Variant.Nil;
            if (info.ActionFuncIndex < 0) return Variant.Nil;    // нет action Do

            if (_tick.FibersStartedThisTick >= MaxFibersStartedPerTick)
            {
                _tick.SpawnsDroppedThisTick++;
                if (_tick.SpawnsDroppedThisTick == 1) // как у spawn: один раз за тик
                    OnWarn?.Invoke(T($"Лимит спавнов за тик ({MaxFibersStartedPerTick}) исчерпан — часть ActivateTrigger проигнорирована.",
                        $"The per-tick spawn limit ({MaxFibersStartedPerTick}) is exhausted — some ActivateTrigger calls were ignored."));
                return Variant.Nil;
            }
            _tick.FibersStartedThisTick++;

            var f = CreateFiber(info.ActionFuncIndex, null, 0, 0, triggerId);
            f.Synchronous = IsModuleSync(info.ModuleIndex);
            if ((uint)triggerId < (uint)_trigStats.Length)
            {
                _trigStats[triggerId].FibersSpawned++;
                _trigStats[triggerId].LastFiredTime = _time;
            }
            _runQueue.Enqueue(FiberPool.Pack(f));
            return f.Handle;
        }

        private void KillFiberHandle(Variant handle)
        {
            var f = _fibers.ResolveHandle(handle);
            if (f == null) return;
            // НЕ ТОЛЬКО ТЕКУЩИЙ, А ЛЮБОЙ ИСПОЛНЯЕМЫЙ (RPG, ревью 2026-10-18, VM-04). При цепочке «файбер A →
            // хост → Raise → обработчик B» текущим считается B, а A тоже Running и ждёт возврата из хоста ниже
            // по нативному стеку. Раньше убийство A из B возвращало A в пул посреди исполнения: A продолжал
            // работать на освобождённом объекте, а следующий Rent отдавал его второму файберу.
            if (f.State == FiberState.Running)
            {
                f.KillRequested = true; // VM остановится после текущего опкода (или по возврату из хоста)
                return;
            }
            _fibers.Return(f); // версия бампается — записи в очередях/куче протухают
        }

        private void KillTriggerFibers(int triggerId)
        {
            for (int i = 0; i < _fibers.SlotCount; i++)
            {
                var f = _fibers.Slot(i);
                if (f == null || f.State == FiberState.Free || f.TriggerId != triggerId) continue;
                if (f.State == FiberState.Running) { f.KillRequested = true; continue; } // VM-04: любой исполняемый, не только текущий
                _fibers.Return(f);
            }
        }

        // ===================================================================
        // Подписки listener: attach / detach / диспатч-вспомогательное
        // ===================================================================

        private Fiber CreateAttachedFiber(int funcIndex, Attachment att, Variant[] args, int argBase, int argc)
        {
            var f = CreateFiber(funcIndex, args, argBase, argc, -1);
            f.AttachIndex = att.Index;
            f.AttachFields = att.Fields;
            f.AttachSelf = att.Target;
            return f;
        }

        private Attachment ResolveSub(Variant sub)
        {
            if (sub.Type != VariantType.Sub) return null;
            int idx = sub.Index;
            if ((uint)idx >= (uint)_attachments.Count) return null;
            var a = _attachments[idx];
            return a.Active && a.Version == sub.Version ? a : null;
        }

        internal Variant AttachListener(int listenerId, Variant target)
        {
            if (_prog == null || (uint)listenerId >= (uint)_prog.Listeners.Length) return Variant.Nil;
            if (target.Type != VariantType.Entity || !Entities.IsValid(target))
            {
                OnWarn?.Invoke(T("Engine.Attach: цель не является живой сущностью — подписка не создана.",
                    "Engine.Attach: the target is not a live entity — no subscription created."));
                return Variant.Nil;
            }
            var info = _prog.Listeners[listenerId];
            if (!_moduleEnabled[info.ModuleIndex]) return Variant.Nil;

            Attachment att;
            if (_freeAttachments.Count > 0) att = _attachments[_freeAttachments.Pop()];
            else { att = new Attachment { Index = _attachments.Count }; _attachments.Add(att); }
            att.ListenerId = listenerId;
            att.Target = target;
            att.TargetKey = PackEntity(target);
            att.Active = true;
            att.Finalizing = false;

            var pool = _attachFieldPools[listenerId];
            att.Fields = pool.Count > 0 ? pool.Pop()
                       : info.FieldCount > 0 ? new Variant[info.FieldCount]
                       : Array.Empty<Variant>();

            if (!_subsByEntity.TryGetValue(att.TargetKey, out var list))
                _subsByEntity[att.TargetKey] = list = new List<int>();
            list.Add(att.Index);
            _liveAttachments++;

            // сброс полей к инициализаторам — ВНЕ бюджета: это константные
            // выражения (мгновенно), а отложить их нельзя — обработчик события
            // мог бы прочитать мусор из переиспользованного пулом массива
            if (info.InitFuncIndex >= 0)
            {
                var fi = CreateAttachedFiber(info.InitFuncIndex, att, null, 0, 0);
                var prev = _current;
                _current = fi;
                fi.State = FiberState.Running;
                _runDepth++;
                try
                {
                    if (_vm.Run(fi, InitInstructionLimit) == RunResult.OutOfBudget)
                        OnError?.Invoke(T($"listener '{info.Name}': инициализация полей подписки не уложилась в " +
                                        $"{InitInstructionLimit} инструкций и прервана.",
                            $"listener '{info.Name}': initialization of the subscription fields did not fit into " +
                            $"{InitInstructionLimit} instructions and was aborted."));
                }
                finally { _runDepth--; _current = prev; }
                _fibers.Return(fi);
            }

            // OnSubscribe — обычный файбер подписки (может wait/spawn)
            if (info.OnSubscribeFunc >= 0)
            {
                var fs = CreateAttachedFiber(info.OnSubscribeFunc, att, null, 0, 0);
                fs.Synchronous = IsModuleSync(info.ModuleIndex);
                RunFiberNow(fs, synchronous: RaiseRunsToCompletion);
            }

            return Variant.Sub(att.Index, att.Version);
        }

        internal void DetachAllFor(int listenerId, Variant target)
        {
            if (target.Type != VariantType.Entity) return;
            if (!_subsByEntity.TryGetValue(PackEntity(target), out var list)) return;
            var snap = RentSubScratch(list); // DetachCore правит список — идём по снапшоту
            try
            {
                for (int si = 0; si < snap.Count; si++)
                {
                    var a = _attachments[snap[si]];
                    if (a.Active && a.ListenerId == listenerId) DetachCore(a);
                }
            }
            finally { ReturnSubScratch(snap); }
        }

        /// <summary>
        /// Полное уничтожение подписки: убить её файберы → OnUnsubscribe (синхронно,
        /// поля ещё живы) → снять с сущности → блок полей в пул, версия протухает.
        /// Если detach зовёт файбер этой же подписки — он получает KillRequested,
        /// VM остановит его сразу после текущей Engine-операции, к полям он больше
        /// не прикоснётся.
        /// </summary>
        private void DetachCore(Attachment att)
        {
            if (!att.Active || att.Finalizing) return;
            att.Finalizing = true;

            for (int i = 0; i < _fibers.SlotCount; i++)
            {
                var f = _fibers.Slot(i);
                if (f == null || f.State == FiberState.Free || f.AttachIndex != att.Index) continue;
                if (f.State == FiberState.Running) { f.KillRequested = true; continue; } // VM-04: любой исполняемый, не только текущий
                _fibers.Return(f);
            }

            var info = _prog.Listeners[att.ListenerId];
            if (info.OnUnsubscribeFunc >= 0)
            {
                // wait/spawn в OnUnsubscribe запрещены компилятором (E0178) —
                // страховка на случай обхода через func: незавершившийся файбер гасим
                var fu = CreateAttachedFiber(info.OnUnsubscribeFunc, att, null, 0, 0);
                var prev = _current;
                _current = fu;
                fu.State = FiberState.Running;
                RunResult r;
                _runDepth++;
                try { r = _vm.Run(fu, MaxInstructionsPerFiberRun); }
                finally { _runDepth--; _current = prev; }
                if (r != RunResult.Completed && r != RunResult.Errored)
                    OnError?.Invoke(T($"listener '{info.Name}'.OnUnsubscribe должен завершаться немедленно — файбер остановлен.",
                        $"listener '{info.Name}'.OnUnsubscribe must finish immediately — the fiber was stopped."));
                _fibers.Return(fu);
            }

            if (_subsByEntity.TryGetValue(att.TargetKey, out var list))
            {
                list.Remove(att.Index);
                if (list.Count == 0) _subsByEntity.Remove(att.TargetKey);
            }
            if (att.Fields != null && att.Fields.Length > 0)
                _attachFieldPools[att.ListenerId].Push(att.Fields);
            att.Fields = null;
            att.Active = false;
            att.Finalizing = false;
            att.Version++; // все хэндлы Subscription на неё протухают
            _freeAttachments.Push(att.Index);
            _liveAttachments--;
        }

        private void KillAllFibers()
        {
            for (int i = 0; i < _fibers.SlotCount; i++)
            {
                var f = _fibers.Slot(i);
                if (f == null || f.State == FiberState.Free) continue;
                if (f.State == FiberState.Running) { f.KillRequested = true; continue; } // VM-04: любой исполняемый, не только текущий
                _fibers.Return(f);
            }
        }

        // ===================================================================
        // Публичные удобства для хоста
        // ===================================================================

        /// <summary>
        /// Хост сообщает: объект умер. Сначала снимаются его подписки listener
        /// (OnUnsubscribe видит ещё живой хэндл — симметрично OnUnitDied), затем
        /// хэндлы протухают.
        /// </summary>
        public void InvalidateEntity(object o)
        {
            try
            {
                if (Entities.TryGetHandle(o, out var h)
                    && _subsByEntity.TryGetValue(PackEntity(h), out var list))
                {
                    var snap = RentSubScratch(list);
                    try
                    {
                        for (int si = 0; si < snap.Count; si++)
                        {
                            var a = _attachments[snap[si]];
                            // версия цели: слот подписки мог быть переиспользован вложенным attach
                            if (a.Active && a.TargetKey == PackEntity(h)) DetachCore(a);
                        }
                    }
                    finally { ReturnSubScratch(snap); }
                }
            }
            finally
            {
                // что бы ни случилось в OnUnsubscribe — хэндлы мёртвого объекта обязаны протухнуть
                Entities.Invalidate(o);
            }
        }

        /// <summary>Включить/выключить триггер по имени (для редактора/консоли).</summary>
        public bool SetTriggerEnabled(string name, bool enabled)
        {
            if (_prog == null || !_prog.TriggerIdByName.TryGetValue(name, out int id)) return false;
            _triggerEnabled[id] = enabled;
            return true;
        }

        /// <summary>Mark-and-sweep динамических строк (совместимость; зовёт общий Collect).</summary>
        public int CollectStrings() => Collect().Strings;

        /// <summary>Что освободила сборка.</summary>
        public readonly struct SweepResult
        {
            public readonly int Strings;
            public readonly int Collections;
            public SweepResult(int strings, int collections) { Strings = strings; Collections = collections; }
        }

        // рабочий список трассировки: коллекции могут содержать коллекции.
        // Циклов быть не может (рекурсивный тип невыразим), но разделяемые ссылки
        // — да, поэтому MarkCollection отсекает повторную пометку.
        private readonly Stack<Variant> _gcWork = new Stack<Variant>();

        /// <summary>
        /// Общая сборка строк и коллекций: один обход корней, две пометки.
        /// Корни: статики, стеки живых файберов, снапшоты for-in, поля активных
        /// подписок, аргументы поднимаемого события.
        ///
        /// ЧТО КОРНЕМ НЕ ЯВЛЯЕТСЯ: Variant, который придержал у себя хостовый код
        /// между тиками. Благодаря версиям хэндлов это не тихая порча, а понятная
        /// ScriptError при следующем обращении — но полагаться на такой хэндл нельзя.
        /// </summary>
        public SweepResult Collect()
        {
            _gcWork.Clear();   // страховка: после исключения посреди трассировки список мог остаться грязным
            Strings.BeginSweep();
            Collections.BeginSweep();
            bool entities = EntitySweepThreshold > 0;
            if (entities) Entities.BeginSweep();
            _markEntities = entities;

            for (int i = 0; i < _statics.Length; i++) MarkValue(_statics[i]);
            MarkHotLiterals();

            for (int i = 0; i < _raiseArgCount && i < _raiseArgs.Length; i++) MarkValue(_raiseArgs[i]);

            for (int i = 0; i < _fibers.SlotCount; i++)
            {
                var f = _fibers.Slot(i);
                if (f == null || f.State == FiberState.Free) continue;
                for (int s = 0; s < f.Sp; s++) MarkValue(f.Stack[s]);

                // снапшоты активных for-in — ПОЛНОЦЕННЫЙ корень: элемент может быть
                // удалён из исходной коллекции прямо в теле цикла (что язык явно
                // разрешает), и тогда буфер файбера — единственная живая ссылка
                for (int d = 0; d < f.IterDepth && d < f.IterCounts.Length; d++)
                {
                    var buf = f.IterBufs[d];
                    if (buf == null) continue;
                    int n = f.IterCounts[d];
                    if (n > buf.Length) n = buf.Length;
                    for (int k = 0; k < n; k++) MarkValue(buf[k]);
                }
            }

            for (int i = 0; i < _attachments.Count; i++)
            {
                var a = _attachments[i];
                if (!a.Active) continue;
                // ЦЕЛЬ ПОДПИСКИ — КОРЕНЬ: подписка ключуется её хэндлом, и отпустить цель
                // значило бы оставить подписку на объекте, которого реестр больше не знает.
                if (entities) Entities.Mark(a.Target);
                if (a.Fields == null) continue;
                for (int s = 0; s < a.Fields.Length; s++) MarkValue(a.Fields[s]);
            }

            TraceReachable();

            int coll = Collections.EndSweep();
            int strs = Strings.EndSweep();
            int ents = entities ? Entities.EndSweep() : 0;
            _markEntities = false;
            _tick.StringsSwept += strs;
            _tick.CollectionsSwept += coll;
            _tick.EntitiesSwept += ents;
            return new SweepResult(strs, coll);
        }

        /// <summary>Помечать ли сущности в текущем Collect (VM-01).</summary>
        private bool _markEntities;

        private void MarkValue(Variant v)
        {
            switch (v.Type)
            {
                case VariantType.Str:
                    Strings.Mark(v.StrId);
                    break;
                case VariantType.Array:
                case VariantType.List:
                case VariantType.Map:
                    if (Collections.MarkCollection(v)) _gcWork.Push(v);
                    break;
                case VariantType.Entity:
                    if (_markEntities) Entities.Mark(v);
                    break;
            }
        }

        /// <summary>Транзитивный обход содержимого достижимых коллекций.</summary>
        private void TraceReachable()
        {
            while (_gcWork.Count > 0)
            {
                var c = _gcWork.Pop();
                switch (c.Type)
                {
                    case VariantType.Array:
                    {
                        var a = Collections.GetArrayData(c.CollId);
                        if (a == null) break;
                        for (int i = 0; i < a.Length; i++) MarkValue(a[i]);
                        break;
                    }
                    case VariantType.List:
                    {
                        Collections.GetListData(c.CollId, out var buf, out int n);
                        for (int i = 0; i < n; i++) MarkValue(buf[i]);
                        break;
                    }
                    default:
                    {
                        foreach (var kv in Collections.GetMapData(c.CollId))
                        {
                            MarkValue(kv.Key);
                            MarkValue(kv.Value);
                        }
                        break;
                    }
                }
            }
        }

        internal void ReportFiberError(Fiber f, string message)
        {
            if ((uint)f.TriggerId < (uint)_trigStats.Length)
            {
                _trigStats[f.TriggerId].ErrorCount++;
                _trigStats[f.TriggerId].LastError = message;
            }

            // ПОВТОРЫ ОДНОГО МЕСТА — СВОДКОЙ (RPG, ревью 2026-10-18, VM-05). Обработчик тикового события
            // со сломанной строкой падает каждый такт у каждой сущности: раньше это были тысячи
            // одинаковых OnError в секунду (строка, стек, лог и запись в файл у хоста). Теперь первые
            // ErrorRepeatsInFull ошибок места — целиком, дальше — «повторилось N раз» не чаще раза в секунду.
            long key = 0;
            if (f.FrameCount > 0)
            {
                var top = f.Frames[f.FrameCount - 1];
                key = ((long)top.Func << 32) | (uint)top.Ip;
            }

            _errorsSeen.TryGetValue(key, out var seen);
            seen.Count++;

            long now = System.Diagnostics.Stopwatch.GetTimestamp();

            if (seen.Count <= ErrorRepeatsInFull)
            {
                seen.ReportedAt = now;
                _errorsSeen[key] = seen;
                OnError?.Invoke(T($"Ошибка скрипта: {message}\n{_vm.BuildTrace(f)}", $"Script error: {message}\n{_vm.BuildTrace(f)}"));
                return;
            }

            seen.Unreported++;

            if (now - seen.ReportedAt >= System.Diagnostics.Stopwatch.Frequency)
            {
                OnError?.Invoke(T($"Ошибка скрипта повторилась ещё {seen.Unreported} раз (всего {seen.Count}): {message}\n{_vm.BuildTrace(f)}",
                    $"Script error repeated {seen.Unreported} more times ({seen.Count} total): {message}\n{_vm.BuildTrace(f)}"));
                seen.Unreported = 0;
                seen.ReportedAt = now;
            }

            _errorsSeen[key] = seen;
        }

        /// <summary>Сколько первых ошибок одного места отдаются в OnError целиком (VM-05).</summary>
        public int ErrorRepeatsInFull = 3;

        private struct ErrorSeen
        {
            public int Count;
            public int Unreported;
            public long ReportedAt;
        }

        private readonly Dictionary<long, ErrorSeen> _errorsSeen = new Dictionary<long, ErrorSeen>();

        // ===================================================================
        // Статистика / интроспекция
        // ===================================================================

        /// <summary>Снимок состояния движка. Дёшево, без аллокаций (value-тип).</summary>
        public EngineStats GetStats()
        {
            var s = _tick; // копия накопителей за текущий тик
            int running = 0, sleeping = 0, yielded = 0, ready = 0, live = 0;
            for (int i = 0; i < _fibers.SlotCount; i++)
            {
                var f = _fibers.Slot(i);
                if (f == null || f.State == FiberState.Free) continue;
                live++;
                switch (f.State)
                {
                    case FiberState.Running: running++; break;
                    case FiberState.Sleeping: sleeping++; break;
                    case FiberState.YieldedTick: yielded++; break;
                    case FiberState.Ready: ready++; break;
                }
            }
            s.LiveFibers = live;
            s.RunningFibers = running;
            s.SleepingFibers = sleeping;
            s.YieldedFibers = yielded;
            s.ReadyFibers = ready;
            s.DynamicStrings = Strings.DynamicCount;
            s.Collections = Collections.LiveCount;
            s.LiveSubscriptions = _liveAttachments;
            s.LiveEntities = Entities.LiveCount;
            s.Time = _time;
            return s;
        }

        /// <summary>
        /// Пер-триггерная статистика в переданный список (переиспользуйте его,
        /// чтобы не аллоцировать каждый кадр). Живые файберы считаются одним
        /// проходом по пулу.
        /// </summary>
        public void GetTriggerStats(List<TriggerStats> into)
        {
            into.Clear();
            if (_prog == null) return;

            Array.Clear(_aliveByTrigger, 0, _aliveByTrigger.Length);
            for (int i = 0; i < _fibers.SlotCount; i++)
            {
                var f = _fibers.Slot(i);
                if (f == null || f.State == FiberState.Free) continue;
                if ((uint)f.TriggerId < (uint)_aliveByTrigger.Length) _aliveByTrigger[f.TriggerId]++;
            }

            for (int i = 0; i < _prog.Triggers.Length; i++)
            {
                var rs = _trigStats[i];
                var t = _prog.Triggers[i];
                into.Add(new TriggerStats
                {
                    TriggerId = i,
                    Name = t.Name,
                    Module = t.Module,
                    Enabled = _triggerEnabled[i],
                    TimesFired = rs.TimesFired,
                    FibersSpawned = rs.FibersSpawned,
                    FibersAlive = _aliveByTrigger[i],
                    LastFiredTime = rs.LastFiredTime,
                    ErrorCount = rs.ErrorCount,
                    LastError = rs.LastError,
                    InstructionsThisTick = rs.InstructionsThisTick,
                    InstructionsTotal = rs.InstructionsTotal,
                });
            }
        }

        /// <summary>Удобная перегрузка, аллоцирующая новый список (для разовых вызовов).</summary>
        public List<TriggerStats> GetTriggerStats()
        {
            var list = new List<TriggerStats>();
            GetTriggerStats(list);
            return list;
        }

        internal string EnumMemberName(int enumTypeId, int value)
        {
            if (Host.TryGetEnumById(enumTypeId, out var he))
                return (uint)value < (uint)he.Names.Length ? he.Names[value] : null;
            if (_prog != null)
            {
                int idx = enumTypeId - Host.EnumCount;
                if ((uint)idx < (uint)_prog.ScriptEnums.Length)
                {
                    var m = _prog.ScriptEnums[idx].Members;
                    return (uint)value < (uint)m.Length ? m[value] : null;
                }
            }
            return null;
        }

        // ===================================================================
        // IHostContext
        // ===================================================================

        public int InternString(string s) => Strings.Intern(s);
        public string ResolveString(Variant v) => v.IsNil ? null : Strings.Get(v.StrId);
        public Variant WrapObject(object o) => Entities.Register(o);
        public object ResolveObject(Variant v) => Entities.Resolve(v);

        // ===================================================================
        // Мин-куча таймеров
        // ===================================================================

        private void PushTimer(double time, long fiber)
        {
            // страховка инварианта кучи: NaN несравним, поэтому попав внутрь он
            // остаётся там навсегда и блокирует пробуждения, пока сидит в корне.
            // Основная проверка стоит в опкоде Wait, эта — чтобы дыру нельзя было
            // открыть вообще ниоткуда.
            if (double.IsNaN(time)) time = _time;
            if (_timerCount >= _timerTime.Length)
            {
                Array.Resize(ref _timerTime, _timerTime.Length * 2);
                Array.Resize(ref _timerFiber, _timerFiber.Length * 2);
            }
            int i = _timerCount++;
            _timerTime[i] = time;
            _timerFiber[i] = fiber;
            // всплытие
            while (i > 0)
            {
                int p = (i - 1) >> 1;
                if (_timerTime[p] <= _timerTime[i]) break;
                (_timerTime[p], _timerTime[i]) = (_timerTime[i], _timerTime[p]);
                (_timerFiber[p], _timerFiber[i]) = (_timerFiber[i], _timerFiber[p]);
                i = p;
            }
        }

        private long PopTimer()
        {
            long top = _timerFiber[0];
            _timerCount--;
            _timerTime[0] = _timerTime[_timerCount];
            _timerFiber[0] = _timerFiber[_timerCount];
            // просейка вниз
            int i = 0;
            while (true)
            {
                int l = i * 2 + 1, r = l + 1, m = i;
                if (l < _timerCount && _timerTime[l] < _timerTime[m]) m = l;
                if (r < _timerCount && _timerTime[r] < _timerTime[m]) m = r;
                if (m == i) break;
                (_timerTime[m], _timerTime[i]) = (_timerTime[i], _timerTime[m]);
                (_timerFiber[m], _timerFiber[i]) = (_timerFiber[i], _timerFiber[m]);
                i = m;
            }
            return top;
        }
    }
}
