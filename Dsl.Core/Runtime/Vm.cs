using System;
using Dsl.Codegen;

namespace Dsl.Runtime
{
    public enum RunResult : byte
    {
        Completed,   // файбер дошёл до конца (или был убит)
        Waited,      // приостановлен wait N — движок положит в таймеры
        Yielded,     // приостановлен до следующего тика (wait until)
        OutOfBudget, // исчерпан бюджет инструкций этого запуска — состояние сохранено, можно продолжить
        Errored,     // скриптовая ошибка — файбер мёртв, отчёт ушёл хосту
    }

    /// <summary>
    /// Интерпретатор байткода. Исполняет ОДИН файбер до завершения или
    /// приостановки. Горячий путь без аллокаций: стек значений растёт
    /// амортизированно и переживает возврат файбера в пул; строки собираются
    /// в scratch-буфере StringTable.
    /// </summary>
    public sealed class Vm
    {
        private readonly ScriptEngine _engine;

        internal CompiledProgram Prog;
        internal Variant[] Statics;
        internal int[] LitIds; // индекс литерала -> интернированный id

        /// <summary>Сколько инструкций исполнил последний завершившийся Run — движок списывает это с бюджета тика.</summary>
        public int LastInstructionCount => _lastInstr;
        private int _instr;
        private int _lastInstr;

        /// <summary>
        /// Предел глубины скриптовых вызовов внутри одного файбера. Без него
        /// прямая или взаимная рекурсия раздувает Frames/Stack до OutOfMemory —
        /// бюджет инструкций от этого не спасает, потому что память кончается
        /// раньше, чем счётчик.
        /// </summary>
        public int MaxCallDepth = 512;

        public Vm(ScriptEngine engine)
        {
            _engine = engine;
        }

        /// <summary>
        /// Исполнить файбер, но не более <paramref name="cap"/> инструкций за этот
        /// вызов. Если файбер не завершился и не приостановился сам (wait/yield),
        /// а упёрся в cap — состояние сохраняется, возвращается OutOfBudget, и
        /// движок решает: продолжить позже или убить (политика бюджета).
        /// </summary>
        public RunResult Run(Fiber f, int cap)
        {
            // Run РЕЕНТЕРАБЕЛЕН: хостовый метод посреди файбера может поднять
            // событие, а Engine.Attach — прогнать инициализацию полей подписки;
            // оба заходят сюда повторно. Счётчик инструкций обязан быть сохранён
            // и восстановлен, иначе вложенный запуск обнуляет бюджет ВНЕШНЕГО
            // файбера, проверка `_instr >= cap` перестаёт срабатывать, и цикл
            // без wait висит вечно, пробивая и MaxInstructionsPerFiberRun,
            // и StuckInstructionLimit.
            int outer = _instr;
            _instr = 0;
            try
            {
                return RunCore(f, cap);
            }
            catch (ScriptError ex)
            {
                _engine.ReportFiberError(f, ex.MessageFor(_engine.Language));
                return RunResult.Errored;
            }
            catch (Exception ex)
            {
                // защита движка: любые неожиданные исключения хостовых биндингов
                // тоже гасят только файбер
                // СТЕК C# ЦЕЛИКОМ (VM-05): по одному Message метод хоста, бросивший исключение, не найти.
                _engine.ReportFiberError(f, _engine.T("Внутренняя ошибка: " + ex, "Internal error: " + ex));
                return RunResult.Errored;
            }
            finally
            {
                _lastInstr = _instr;  // читает вызывающий сразу после Run
                _instr = outer;       // внешний файбер продолжает со своим счётчиком
            }
        }

        private RunResult RunCore(Fiber f, int cap)
        {
            var stack = f.Stack;
            int sp = f.Sp;
            // Счётчик инструкций и вершина стека — ЛОКАЛИ, push развёрнут на месте.
            // Раньше push был локальной функцией: она захватывала sp и stack в
            // структуру-замыкание, JIT держал их в памяти, а не в регистрах, и каждая
            // инструкция платила за это (9.0 → 5.8 нс на инструкцию на CoreCLR x64).
            // Инвариант: _instr записывается обратно на КАЖДОМ выходе из RunCore.
            int instr = _instr;

            while (f.FrameCount > 0)
            {
                ref var frame = ref f.Frames[f.FrameCount - 1];
                var chunk = Prog.Functions[frame.Func];
                var code = chunk.Code;
                int ip = frame.Ip;

                try
                {
                    while (true)
                    {
                    if (instr >= cap)
                    {
                        // бюджет запуска исчерпан — сохраняем состояние и отдаём
                        // управление движку; файбер можно продолжить позже
                        frame.Ip = ip;
                        f.Sp = sp;
                        { _instr = instr; return RunResult.OutOfBudget; }
                    }
                    instr++;

                    var ins = code[ip++];
                    switch (ins.Op)
                    {
                        case OpCode.Nop: break;

                        // ----- константы -----
                        case OpCode.PushNil: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Nil; } break;
                        case OpCode.PushTrue: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(true); } break;
                        case OpCode.PushFalse: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(false); } break;
                        case OpCode.PushInt: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Int(ins.A); } break;
                        case OpCode.PushFloat: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Float(BitConverter.Int32BitsToSingle(ins.A)); } break;
                        case OpCode.PushDouble:
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Double(BitConverter.Int64BitsToDouble(((long)ins.B << 32) | (uint)ins.A)); }
                            break;
                        case OpCode.PushStr: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Str(LitIds[ins.A]); } break;
                        case OpCode.PushEnum: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Enum(ins.A, ins.B); } break;

                        // ----- локали / статики -----
                        case OpCode.LoadLocal: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = stack[frame.Base + ins.A]; } break;
                        case OpCode.StoreLocal: stack[frame.Base + ins.A] = stack[--sp]; break;
                        case OpCode.LoadStatic: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Statics[ins.A]; } break;
                        case OpCode.StoreStatic: Statics[ins.A] = stack[--sp]; break;

                        // ----- снапшот-итерация for-in (буферы на файбере) -----
                        case OpCode.IterBegin:
                        {
                            var coll = stack[--sp];
                            int bufId = f.IterDepth;
                            int n;
                            // Len проверяет версию хэндла: ниже данные берутся напрямую по id,
                            // и протухший хэндл давал NullReference («Внутренняя ошибка») либо
                            // молча итерировал чужую коллекцию, занявшую тот же слот
                            if (coll.Type == VariantType.Array || coll.Type == VariantType.List || coll.Type == VariantType.Map)
                                _engine.Collections.Len(coll);
                            switch (coll.Type)
                            {
                                case VariantType.Array:
                                {
                                    var a = _engine.Collections.GetArrayData(coll.CollId);
                                    n = a.Length;
                                    f.EnsureIter(bufId, n);
                                    Array.Copy(a, f.IterBufs[bufId], n);
                                    break;
                                }
                                case VariantType.List:
                                {
                                    _engine.Collections.GetListData(coll.CollId, out var b, out n);
                                    f.EnsureIter(bufId, n);
                                    Array.Copy(b, f.IterBufs[bufId], n);
                                    break;
                                }
                                case VariantType.Map:
                                {
                                    var m = _engine.Collections.GetMapData(coll.CollId);
                                    n = m.Count;
                                    f.EnsureIter(bufId, n);
                                    int im = 0;
                                    foreach (var k in m.Keys) f.IterBufs[bufId][im++] = k;
                                    break;
                                }
                                case VariantType.Nil:
                                    throw new ScriptError(_engine.T("Итерация по null-коллекции.", "Iterating over a null collection."));
                                default:
                                    throw new ScriptError(_engine.T($"for-in ожидает коллекцию, получен {coll.Type}.",
                                        $"for-in expects a collection, got {coll.Type}."));
                            }
                            f.IterCounts[bufId] = n;
                            f.IterDepth++;
                            stack[frame.Base + ins.A] = Variant.Int(bufId);
                            break;
                        }

                        case OpCode.IterNext:
                        {
                            int iterBase = frame.Base;
                            int idx = stack[iterBase + ins.A].AsInt;      // A   = idx
                            var src = stack[iterBase + ins.A + 1];        // A+1 = coll
                            int bufId = stack[iterBase + ins.A + 2].AsInt; // A+2 = bufId
                            var buf = f.IterBufs[bufId];
                            int cnt = f.IterCounts[bufId];

                            bool has = false;
                            Variant elem = default;
                            if (src.Type == VariantType.Map)
                            {
                                // ключи, удалённые после входа в цикл, молча пропускаются
                                var m = _engine.Collections.GetMapData(src.CollId);
                                while (idx < cnt)
                                {
                                    var k = buf[idx++];
                                    if (m.ContainsKey(k)) { elem = k; has = true; break; }
                                }
                            }
                            else if (idx < cnt)
                            {
                                elem = buf[idx++];
                                has = true;
                            }

                            stack[iterBase + ins.A] = Variant.Int(idx);
                            if (has) stack[iterBase + ins.B] = elem;
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(has); }
                            break;
                        }

                        case OpCode.IterEnd:
                            if (f.IterDepth > 0) f.IterDepth--;
                            break;

                        // поля текущей подписки listener (блок висит на файбере)
                        case OpCode.LoadAttach: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = f.AttachFields[ins.A]; } break;
                        case OpCode.StoreAttach: f.AttachFields[ins.A] = stack[--sp]; break;
                        case OpCode.PushSelf: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = f.AttachSelf; } break;

                        // ----- хостовые свойства -----
                        case OpCode.LoadField:
                        {
                            var objV = stack[--sp];
                            var obj = _engine.Entities.Resolve(objV);
                            if (obj == null) throw new ScriptError(_engine.T("Чтение свойства у null.", "Reading a property of null."));
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = _engine.Host.Getter(ins.A)(_engine, obj); }
                            break;
                        }
                        case OpCode.StoreField:
                        {
                            var value = stack[--sp];
                            var objV = stack[--sp];
                            var obj = _engine.Entities.Resolve(objV);
                            if (obj == null) throw new ScriptError(_engine.T("Запись свойства у null.", "Writing a property of null."));
                            var setter = _engine.Host.Setter(ins.A);
                            if (setter == null) throw new ScriptError(_engine.T("Свойство только для чтения.", "The property is read-only."));
                            setter(_engine, obj, value);
                            break;
                        }

                        // ----- арифметика (динамическая по типу) -----
                        case OpCode.Add:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            if (a.Type == VariantType.Int && b.Type == VariantType.Int)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Int(a.AsInt + b.AsInt); }
                            else if (a.Type == VariantType.Double || b.Type == VariantType.Double)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Double(a.ToD() + b.ToD()); }
                            else
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Float(a.ToF() + b.ToF()); }
                            break;
                        }
                        case OpCode.Sub:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            if (a.Type == VariantType.Int && b.Type == VariantType.Int)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Int(a.AsInt - b.AsInt); }
                            else if (a.Type == VariantType.Double || b.Type == VariantType.Double)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Double(a.ToD() - b.ToD()); }
                            else
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Float(a.ToF() - b.ToF()); }
                            break;
                        }
                        case OpCode.Mul:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            if (a.Type == VariantType.Int && b.Type == VariantType.Int)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Int(a.AsInt * b.AsInt); }
                            else if (a.Type == VariantType.Double || b.Type == VariantType.Double)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Double(a.ToD() * b.ToD()); }
                            else
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Float(a.ToF() * b.ToF()); }
                            break;
                        }
                        case OpCode.Div:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            if (a.Type == VariantType.Int && b.Type == VariantType.Int)
                            {
                                if (b.AsInt == 0) throw new ScriptError(_engine.T("Деление на ноль.", "Division by zero."));
                                // int.MinValue / -1 не представимо в int: без этой
                                // проверки CLR бросит OverflowException, и автор скрипта
                                // увидит бесполезное «Внутренняя ошибка»
                                if (a.AsInt == int.MinValue && b.AsInt == -1)
                                    throw new ScriptError(_engine.T("Переполнение: результат -2147483648 / -1 не помещается в int.",
                                        "Overflow: the result of -2147483648 / -1 does not fit in int."));
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Int(a.AsInt / b.AsInt); }
                            }
                            else
                            {
                                if (a.Type == VariantType.Double || b.Type == VariantType.Double)
                                    { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Double(a.ToD() / b.ToD()); }
                                else
                                    { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Float(a.ToF() / b.ToF()); } // float: inf допустим
                            }
                            break;
                        }
                        case OpCode.Mod:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            if (b.AsInt == 0) throw new ScriptError(_engine.T("Остаток от деления на ноль.", "Remainder of division by zero."));
                            // int.MinValue % -1 математически 0, но в C# это
                            // implementation-defined (может бросить OverflowException)
                            if (a.AsInt == int.MinValue && b.AsInt == -1) { { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Int(0); } break; }
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Int(a.AsInt % b.AsInt); }
                            break;
                        }
                        case OpCode.Neg:
                        {
                            var a = stack[--sp];
                            if (a.Type == VariantType.Int) { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Int(-a.AsInt); }
                            else if (a.Type == VariantType.Double) { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Double(-a.AsDouble); }
                            else { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Float(-a.ToF()); }
                            break;
                        }

                        // ----- сравнения -----
                        case OpCode.Eq:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.Equals(b)); }
                            break;
                        }
                        case OpCode.Ne:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(!a.Equals(b)); }
                            break;
                        }
                        case OpCode.Lt:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            if (a.Type == VariantType.Int && b.Type == VariantType.Int)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.AsInt < b.AsInt); }
                            else if (a.Type == VariantType.Double || b.Type == VariantType.Double)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.ToD() < b.ToD()); }
                            else
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.ToF() < b.ToF()); }
                            break;
                        }
                        case OpCode.Le:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            if (a.Type == VariantType.Int && b.Type == VariantType.Int)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.AsInt <= b.AsInt); }
                            else if (a.Type == VariantType.Double || b.Type == VariantType.Double)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.ToD() <= b.ToD()); }
                            else
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.ToF() <= b.ToF()); }
                            break;
                        }
                        case OpCode.Gt:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            if (a.Type == VariantType.Int && b.Type == VariantType.Int)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.AsInt > b.AsInt); }
                            else if (a.Type == VariantType.Double || b.Type == VariantType.Double)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.ToD() > b.ToD()); }
                            else
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.ToF() > b.ToF()); }
                            break;
                        }
                        case OpCode.Ge:
                        {
                            var b = stack[--sp]; var a = stack[--sp];
                            if (a.Type == VariantType.Int && b.Type == VariantType.Int)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.AsInt >= b.AsInt); }
                            else if (a.Type == VariantType.Double || b.Type == VariantType.Double)
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.ToD() >= b.ToD()); }
                            else
                                { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(a.ToF() >= b.ToF()); }
                            break;
                        }
                        case OpCode.Not:
                        {
                            var a = stack[--sp];
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(!a.AsBool); }
                            break;
                        }

                        // ----- строки -----
                        case OpCode.Concat:
                        {
                            int n = ins.A;
                            var strings = _engine.Strings;
                            strings.BeginBuild();
                            for (int i = sp - n; i < sp; i++)
                                AppendVariant(strings, stack[i]);
                            sp -= n;
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Str(strings.EndBuildIntern()); }
                            break;
                        }

                        // ----- управление -----
                        case OpCode.Jump: ip = ins.A; break;
                        case OpCode.JumpIfFalse:
                        {
                            var c = stack[--sp];
                            if (!c.AsBool) ip = ins.A;
                            break;
                        }
                        case OpCode.JumpIfTrue:
                        {
                            var c = stack[--sp];
                            if (c.AsBool) ip = ins.A;
                            break;
                        }
                        case OpCode.Pop: sp--; break;

                        // гейт модуля: версии модов в мерж-цепочке проверяют, включён ли их модуль
                        case OpCode.JumpIfModuleOff:
                            if (!_engine.IsModuleEnabledAt(ins.B)) ip = ins.A;
                            break;
                        case OpCode.JumpIfModuleOn:
                            if (_engine.IsModuleEnabledAt(ins.B)) ip = ins.A;
                            break;

                        // ----- вызовы -----
                        case OpCode.CallScript:
                        {
                            int funcIdx = ins.A;
                            int argc = ins.B;
                            if (f.FrameCount >= MaxCallDepth)
                                throw new ScriptError(
                                    _engine.T($"Слишком глубокая вложенность вызовов (предел {MaxCallDepth}) — похоже на бесконечную рекурсию.",
                                        $"Call nesting is too deep (limit {MaxCallDepth}) — looks like infinite recursion."));
                            var callee = Prog.Functions[funcIdx];

                            int newBase = sp - argc;
                            int needed = newBase + callee.LocalCount;
                            if (needed > stack.Length)
                            {
                                f.EnsureStack(needed);
                                stack = f.Stack;
                            }
                            // не переданные аргументами локали — Nil
                            for (int i = newBase + argc; i < newBase + callee.LocalCount; i++)
                                stack[i] = Variant.Nil;
                            sp = newBase + callee.LocalCount;

                            frame.Ip = ip;          // сохранить позицию вызывающего
                            f.Sp = sp;
                            f.PushFrame(funcIdx, newBase);
                            goto FrameSwitch;
                        }

                        case OpCode.CallHost:
                        {
                            int argc = ins.B;
                            int argBase = sp - argc;
                            f.Sp = sp;
                            var ctx = new CallContext(stack, argBase, argc, _engine);
                            _engine.Host.Function(ins.A)(ref ctx);
                            sp = argBase;
                            stack = f.Stack; // хост мог реентерабельно войти в движок
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = ctx.HasResult ? ctx.Result : Variant.Nil; }
                            // ...и там же запросить смерть этого файбера: например
                            // InvalidateEntity(цель) снимает подписку и возвращает её
                            // блок полей в пул. Без этой проверки файбер продолжил бы
                            // писать в массив, уже отданный другой подписке.
                            if (f.KillRequested)
                            {
                                frame.Ip = ip;
                                f.Sp = sp;
                                { _instr = instr; return RunResult.Completed; }
                            }
                            break;
                        }

                        case OpCode.CallEngine:
                        {
                            int argc = ins.B;
                            int argBase = sp - argc;
                            f.Sp = sp;
                            var res = _engine.ExecEngineOp((EngineOp)ins.A, f, argBase, argc);
                            sp = argBase;
                            stack = f.Stack; // обновить ДО Push: движок мог вырастить стек
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = res; }
                            if (f.KillRequested)
                            {
                                frame.Ip = ip;
                                f.Sp = sp;
                                { _instr = instr; return RunResult.Completed; } // самоуничтожение через Engine.Kill
                            }
                            break;
                        }

                        case OpCode.Spawn:
                        {
                            int argc = ins.B;
                            int argBase = sp - argc;
                            f.Sp = sp;
                            var handle = _engine.SpawnFiber(ins.A, stack, argBase, argc, f.TriggerId);
                            sp = argBase;
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = handle; }
                            break;
                        }

                        // ----- ожидание -----
                        case OpCode.Wait:
                        {
                            var secs = stack[--sp];
                            float pending = secs.ToF();
                            // NaN отравляет мин-кучу таймеров: его нельзя ни извлечь
                            // (NaN <= time ложно), ни выбрать при просеивании вниз
                            // (NaN < x ложно) — он остаётся в куче навсегда, ломает
                            // инвариант и блокирует пробуждения, пока сидит в корне.
                            // Infinity просто вешает файбер до перезагрузки.
                            if (float.IsNaN(pending) || float.IsInfinity(pending))
                                throw new ScriptError(
                                    _engine.T("wait: длительность должна быть конечным числом, получено " +
                                    pending.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".",
                                        "wait: the duration must be a finite number, got " +
                                        pending.ToString(System.Globalization.CultureInfo.InvariantCulture) + "."));
                            f.PendingWaitSeconds = pending;
                            frame.Ip = ip;
                            f.Sp = sp;
                            { _instr = instr; return RunResult.Waited; }
                        }
                        case OpCode.YieldTick:
                        {
                            frame.Ip = ip;
                            f.Sp = sp;
                            { _instr = instr; return RunResult.Yielded; }
                        }

                        case OpCode.Return:
                        {
                            var ret = ins.A == 1 ? stack[--sp] : Variant.Nil;
                            sp = frame.Base;
                            f.FrameCount--;
                            if (f.FrameCount == 0)
                            {
                                f.Sp = sp;
                                { _instr = instr; return RunResult.Completed; }
                            }
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = ret; } // результат — вызывающему
                            f.Sp = sp;
                            goto FrameSwitch;
                        }

                        // ----- коллекции -----
                        case OpCode.NewArray:
                        {
                            var size = stack[--sp];
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = _engine.Collections.NewArray(size.AsInt); }
                            break;
                        }
                        case OpCode.NewList: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = _engine.Collections.NewList(); } break;
                        case OpCode.NewMap: { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = _engine.Collections.NewMap(); } break;

                        case OpCode.ArrayLit:
                        {
                            int n = ins.A;
                            var arr = _engine.Collections.NewArray(n);
                            for (int i = 0; i < n; i++)
                                _engine.Collections.Set(arr, Variant.Int(i), stack[sp - n + i]);
                            sp -= n;
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = arr; }
                            break;
                        }

                        case OpCode.Index:
                        {
                            var idx = stack[--sp];
                            var coll = stack[--sp];
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = _engine.Collections.Get(coll, idx); }
                            break;
                        }
                        case OpCode.StoreIndex:
                        {
                            var value = stack[--sp];
                            var idx = stack[--sp];
                            var coll = stack[--sp];
                            _engine.Collections.Set(coll, idx, value);
                            break;
                        }
                        case OpCode.Len:
                        {
                            var coll = stack[--sp];
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Int(_engine.Collections.Len(coll)); }
                            break;
                        }
                        case OpCode.ListAdd:
                        {
                            var value = stack[--sp];
                            var coll = stack[--sp];
                            _engine.Collections.ListAdd(coll, value);
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Nil; } // вызовы всегда оставляют одно значение
                            break;
                        }
                        case OpCode.ListClear:
                        {
                            var coll = stack[--sp];
                            _engine.Collections.ListClear(coll);
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Nil; }
                            break;
                        }
                        case OpCode.MapHas:
                        {
                            var key = stack[--sp];
                            var coll = stack[--sp];
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Bool(_engine.Collections.MapHas(coll, key)); }
                            break;
                        }
                        case OpCode.MapRemove:
                        {
                            var key = stack[--sp];
                            var coll = stack[--sp];
                            _engine.Collections.MapRemove(coll, key);
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Nil; }
                            break;
                        }

                        case OpCode.ToDouble:
                        {
                            var v = stack[sp - 1];
                            stack[sp - 1] = Variant.Double(v.ToD());
                            break;
                        }
                        case OpCode.IntToFloat:
                        {
                            var a = stack[--sp];
                            { if (sp >= stack.Length) { f.EnsureStack(sp + 1); stack = f.Stack; } stack[sp++] = Variant.Float(a.AsInt); }
                            break;
                        }

                        default:
                            throw new ScriptError(_engine.T($"Неизвестный опкод {ins.Op}.", $"Unknown opcode {ins.Op}."));
                    }
                    }
                }
                catch
                {
                    // фиксируем позицию для точного стектрейса и отдаём наверх
                    if (f.FrameCount > 0)
                        f.Frames[f.FrameCount - 1].Ip = ip;
                    f.Sp = sp;
                    _instr = instr;
                    throw;
                }

            FrameSwitch: ;
            }

            f.Sp = sp;
            { _instr = instr; return RunResult.Completed; }
        }

        private void AppendVariant(StringTable strings, Variant v)
        {
            switch (v.Type)
            {
                case VariantType.Str: strings.Append(strings.Get(v.StrId)); break;
                case VariantType.Int: strings.AppendInt(v.AsInt); break;
                case VariantType.Float: strings.AppendFloat(v.AsFloat); break;
                case VariantType.Double: strings.AppendDouble(v.AsDouble); break;
                case VariantType.Bool: strings.AppendBool(v.AsBool); break;
                case VariantType.Nil: strings.Append("null"); break;
                case VariantType.Enum:
                {
                    var name = _engine.EnumMemberName(v.EnumTypeId, v.EnumValue);
                    if (name != null) strings.Append(name);
                    else strings.AppendInt(v.EnumValue);
                    break;
                }
                default:
                    strings.Append("<");
                    strings.Append(v.Type.ToString());
                    strings.Append(">");
                    break;
            }
        }

        /// <summary>Скриптовый стектрейс файбера (для отчёта об ошибке).</summary>
        public string BuildTrace(Fiber f)
        {
            var sb = new System.Text.StringBuilder(); // путь ошибки — аллокации допустимы
            for (int i = f.FrameCount - 1; i >= 0; i--)
            {
                var fr = f.Frames[i];
                var chunk = Prog.Functions[fr.Func];
                int at = fr.Ip > 0 ? fr.Ip - 1 : 0;
                int line = at < chunk.Code.Length ? chunk.Code[at].Line : 0;
                sb.Append(_engine.T("  в ", "  at ")).Append(chunk.Name)
                  .Append(" (").Append(chunk.File).Append(':').Append(line).Append(")\n");
            }
            return sb.ToString();
        }
    }
}
