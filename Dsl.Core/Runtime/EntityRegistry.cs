using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Dsl.Runtime
{
    /// <summary>
    /// Мост «объект хоста ↔ Variant.Entity». Хэндл = (index, version):
    /// после Invalidate версия слота растёт, и все старые хэндлы протухают.
    /// Скрипт, обратившийся к протухшему хэндлу, получает ScriptError
    /// (гибнет его файбер), а не NullReference в движке.
    /// </summary>
    public sealed class EntityRegistry
    {
        private sealed class RefComparer : IEqualityComparer<object>
        {
            public static readonly RefComparer Instance = new RefComparer();
            bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
            int IEqualityComparer<object>.GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
        }

        private object[] _objs;
        private int[] _versions;
        private int _count;
        private readonly Stack<int> _free = new Stack<int>();
        private readonly Dictionary<object, int> _index = new Dictionary<object, int>(RefComparer.Instance);

        public EntityRegistry(int capacity = 256)
        {
            _objs = new object[capacity];
            _versions = new int[capacity];
        }

        /// <summary>Обернуть объект в хэндл (или вернуть уже существующий). null → Nil.</summary>
        public Variant Register(object o)
        {
            if (o == null) return Variant.Nil;
            if (_index.TryGetValue(o, out int existing))
                return Variant.Entity(existing, _versions[existing]);

            int idx;
            if (_free.Count > 0) idx = _free.Pop();
            else
            {
                if (_count >= _objs.Length)
                {
                    System.Array.Resize(ref _objs, _objs.Length * 2);
                    System.Array.Resize(ref _versions, _versions.Length * 2);
                }
                idx = _count++;
            }
            _objs[idx] = o;
            _index[o] = idx;
            return Variant.Entity(idx, _versions[idx]);
        }

        /// <summary>Объект по хэндлу без исключений (для сериализации). false — хэндл протух.</summary>
        public bool TryResolveObject(Variant v, out object o)
        {
            o = null;
            if (v.Type != VariantType.Entity) return false;
            int idx = v.Index;
            if ((uint)idx >= (uint)_count || _versions[idx] != v.Version || _objs[idx] == null) return false;
            o = _objs[idx];
            return true;
        }

        /// <summary>Хэндл живого объекта, если он зарегистрирован (для авто-detach подписок).</summary>
        public bool TryGetHandle(object o, out Variant v)
        {
            if (o != null && _index.TryGetValue(o, out int idx))
            {
                v = Variant.Entity(idx, _versions[idx]);
                return true;
            }
            v = Variant.Nil;
            return false;
        }

        /// <summary>Достать объект по хэндлу. Nil → null; протухший хэндл → ScriptError.</summary>
        public object Resolve(Variant v)
        {
            if (v.IsNil) return null;
            if (v.Type != VariantType.Entity)
                throw new ScriptError("Ожидалась сущность.", "Expected an entity.");
            int idx = v.Index;
            if ((uint)idx >= (uint)_count || _versions[idx] != v.Version || _objs[idx] == null)
                throw new ScriptError("Обращение к уничтоженной сущности (протухший хэндл).", "Access to a destroyed entity (stale handle).");
            return _objs[idx];
        }

        public bool IsValid(Variant v)
        {
            if (v.Type != VariantType.Entity) return false;
            int idx = v.Index;
            return (uint)idx < (uint)_count && _versions[idx] == v.Version && _objs[idx] != null;
        }

        /// <summary>Хост сообщает: объект умер. Все выданные хэндлы протухают.</summary>
        public void Invalidate(object o)
        {
            if (o == null || !_index.TryGetValue(o, out int idx)) return;
            _index.Remove(o);
            _objs[idx] = null;
            _versions[idx]++;
            _free.Push(idx);
        }

        // ===== сборка (RPG, ревью 2026-10-18, VM-01) =====================================
        // Раньше реестр держал СИЛЬНОЙ ссылкой каждый объект, когда-либо ушедший в скрипт, и отпускал
        // только по Invalidate. Хост зовёт Invalidate для «умерших» сущностей, но в скрипт уходят и
        // временные объекты — черновики вида (BuildView), точки (Spot), хендлы квестов, меню: они
        // копились до смерти движка, у гостя — до выхода из игры. Теперь движок помечает хэндлы,
        // достижимые из корней (статики, стеки файберов, подписки, аргументы события, содержимое
        // коллекций), и отпускает остальные. Скрипт, который хэндл не держал, ничего не теряет:
        // при следующей передаче объект получит новый хэндл. Хост хэндлы между тиками не держит
        // (это и раньше было запрещено — см. Collect).

        private bool[] _marks = System.Array.Empty<bool>();

        /// <summary>Живых записей реестра.</summary>
        public int LiveCount => _index.Count;

        internal void BeginSweep()
        {
            if (_marks.Length < _objs.Length) _marks = new bool[_objs.Length];
            else System.Array.Clear(_marks, 0, _count);
        }

        internal void Mark(Variant v)
        {
            int idx = v.Index;
            if ((uint)idx < (uint)_count && _versions[idx] == v.Version && _objs[idx] != null) _marks[idx] = true;
        }

        /// <summary>Отпустить непомеченные. Возвращает, сколько отпущено.</summary>
        internal int EndSweep()
        {
            int swept = 0;
            for (int i = 0; i < _count; i++)
            {
                object o = _objs[i];
                if (o == null || _marks[i]) continue;
                _index.Remove(o);
                _objs[i] = null;
                _versions[i]++;
                _free.Push(i);
                swept++;
            }
            return swept;
        }

        public void Clear()
        {
            for (int i = 0; i < _count; i++)
            {
                if (_objs[i] == null) continue;
                _objs[i] = null;
                _versions[i]++;
            }
            _index.Clear();
            _free.Clear();
            _count = 0;
        }
    }
}
