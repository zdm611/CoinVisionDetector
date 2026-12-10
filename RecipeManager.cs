using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace Camerasample
{
    /// <summary>
    /// 一份参数配方。
    ///
    /// 什么情况下需要多份配方：
    ///   同一条产线要测不同工件（1元硬币 / 5角硬币 / 磨损件），
    ///   每个工件的标称尺寸、公差、标定值、曝光都可能不同。
    ///   换型时不能改代码重编译，只能切换配方。
    ///
    /// 文件位置：{程序目录}\Recipes\{配方名}.json
    /// </summary>
    public class Recipe
    {
        /// <summary>配方名（同时是文件名，不含 .json）</summary>
        public string Name { get; set; } = "默认";

        /// <summary>像素 → 毫米换算系数（每套配方可以有自己的标定值）</summary>
        public double MmPerPixel { get; set; } = 0.039717;

        /// <summary>工件标称尺寸（毫米）</summary>
        public double NominalMm { get; set; } = 25.00;

        /// <summary>公差（毫米，正负对称）</summary>
        public double ToleranceMm { get; set; } = 0.10;

        /// <summary>曝光时间（微秒）。不同亮度环境下可能需要不同曝光</summary>
        public float ExposureUs { get; set; } = 4000f;

        /// <summary>合法值检查。配错参数比用默认值更危险，所以必须校验</summary>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Name))
                throw new InvalidOperationException("配方名不能为空");

            if (MmPerPixel <= 0 || MmPerPixel > 1)
                throw new InvalidOperationException($"[{Name}] MmPerPixel 非法({MmPerPixel})，应在 0~1 之间");

            if (NominalMm <= 0)
                throw new InvalidOperationException($"[{Name}] NominalMm 非法({NominalMm})");

            if (ToleranceMm <= 0)
                throw new InvalidOperationException($"[{Name}] ToleranceMm 非法({ToleranceMm})");

            if (ExposureUs <= 0)
                throw new InvalidOperationException($"[{Name}] ExposureUs 非法({ExposureUs})");
        }

        public override string ToString() => Name;
    }

    /// <summary>
    /// 配方管理器：加载 / 保存 / 切换 / 新建 / 删除配方。
    ///
    /// 目录结构：
    ///   Recipes\1元硬币.json
    ///   Recipes\5角硬币.json
    ///
    /// 空目录时自动创建一份「默认」配方（取当前 AppConfig 的值），
    /// 保证程序第一次运行就有一个可用配方。
    /// </summary>
    public class RecipeManager
    {
        // ============================================================
        //  字段
        // ============================================================

        /// <summary>配方目录完整路径</summary>
        private readonly string _dir;

        /// <summary>已加载的配方列表（按文件名排序）</summary>
        private readonly List<Recipe> _recipes = new List<Recipe>();

        /// <summary>当前选中的配方</summary>
        private Recipe _current;

        /// <summary>日志回调</summary>
        public event Action<string, bool> OnLog;

        // ============================================================
        //  属性
        // ============================================================

        /// <summary>所有可用配方</summary>
        public IReadOnlyList<Recipe> Recipes => _recipes;

        /// <summary>当前配方</summary>
        public Recipe Current => _current;

        /// <summary>当前配方名</summary>
        public string CurrentName => _current?.Name ?? "";

        // ============================================================
        //  构造
        // ============================================================

        public RecipeManager(string dir)
        {
            _dir = Path.IsPathRooted(dir)
                ? dir
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, dir);

            Directory.CreateDirectory(_dir);
        }

        // ============================================================
        //  加载
        // ============================================================

        /// <summary>
        /// 从目录加载所有配方。
        /// 目录为空时，用 fallback 里的参数生成一份「默认」配方。
        /// </summary>
        /// <param name="fallback">目录为空时用于生成默认配方的参数来源</param>
        /// <param name="preferredName">优先选中的配方名（比如配置里记住的上次选择）</param>
        /// <returns>加载成功的配方数</returns>
        public int LoadAll(AppConfig fallback, string preferredName = null)
        {
            _recipes.Clear();

            var files = Directory.GetFiles(_dir, "*.json").OrderBy(f => f).ToArray();

            foreach (var f in files)
            {
                try
                {
                    string json = File.ReadAllText(f, System.Text.Encoding.UTF8);
                    var r = JsonConvert.DeserializeObject<Recipe>(json);

                    if (r == null) continue;

                    // 文件名叫什么，配方就叫什么（避免文件内 Name 和文件名不一致造成混乱）
                    r.Name = Path.GetFileNameWithoutExtension(f);
                    r.Validate();

                    _recipes.Add(r);
                }
                catch (Exception ex)
                {
                    Log($"配方 [{Path.GetFileName(f)}] 加载失败: {ex.Message}", true);
                }
            }

            // 一个都没有 → 用当前配置生成默认配方
            if (_recipes.Count == 0)
            {
                var def = new Recipe
                {
                    Name = "默认",
                    MmPerPixel = fallback.MmPerPixel,
                    NominalMm = fallback.NominalMm,
                    ToleranceMm = fallback.ToleranceMm,
                    ExposureUs = fallback.ExposureUs
                };
                // ⚠ Save() 内部会把配方加进 _recipes，所以这里【不能再 Add 一次】，
                //   否则列表里会出现两份同名配方。
                Save(def);
                Log("配方目录为空，已按当前配置生成「默认」配方", false);
            }

            // 选中：优先找记住了名字的，否则第一份
            _current = _recipes.FirstOrDefault(r => r.Name == preferredName) ?? _recipes[0];

            Log($"加载了 {_recipes.Count} 份配方，当前: {_current.Name}", false);
            return _recipes.Count;
        }

        // ============================================================
        //  切换
        // ============================================================

        /// <summary>
        /// 切换到指定名字的配方。
        /// </summary>
        /// <returns>切换成功返回 true；名字不存在返回 false</returns>
        public bool SwitchTo(string name)
        {
            var r = _recipes.FirstOrDefault(x => x.Name == name);
            if (r == null)
            {
                Log($"配方不存在: {name}", true);
                return false;
            }

            if (ReferenceEquals(r, _current))
                return true;

            string from = CurrentName;
            _current = r;
            Log($"配方切换: {from} → {r.Name}（标称 {r.NominalMm}±{r.ToleranceMm}，曝光 {r.ExposureUs}μs）", false);
            return true;
        }

        // ============================================================
        //  保存 / 新建 / 删除
        // ============================================================

        /// <summary>
        /// 保存配方到文件（按配方名写 Recipes\{Name}.json）。
        /// </summary>
        public bool Save(Recipe r)
        {
            try
            {
                r.Validate();

                string path = Path.Combine(_dir, r.Name + ".json");
                string json = JsonConvert.SerializeObject(r, Formatting.Indented);
                File.WriteAllText(path, json, System.Text.Encoding.UTF8);

                // 更新内存列表
                var exist = _recipes.FirstOrDefault(x => x.Name == r.Name);
                if (exist == null)
                {
                    _recipes.Add(r);
                    _recipes.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
                }
                else if (!ReferenceEquals(exist, r))
                {
                    // 同名但不同对象：用新值覆盖旧条目
                    int idx = _recipes.IndexOf(exist);
                    _recipes[idx] = r;
                    if (ReferenceEquals(_current, exist)) _current = r;
                }

                Log($"配方已保存: {r.Name}", false);
                return true;
            }
            catch (Exception ex)
            {
                Log($"配方保存失败: {ex.Message}", true);
                return false;
            }
        }

        /// <summary>
        /// 新建一份配方（以当前配方为模板，避免从零填参数）。
        /// </summary>
        public Recipe CreateFromCurrent(string newName)
        {
            if (string.IsNullOrWhiteSpace(newName))
                throw new InvalidOperationException("配方名不能为空");

            if (_recipes.Any(x => x.Name == newName))
                throw new InvalidOperationException($"配方已存在: {newName}");

            var r = new Recipe
            {
                Name = newName,
                MmPerPixel = _current?.MmPerPixel ?? 0.039717,
                NominalMm = _current?.NominalMm ?? 25.0,
                ToleranceMm = _current?.ToleranceMm ?? 0.1,
                ExposureUs = _current?.ExposureUs ?? 4000
            };

            Save(r);
            return r;
        }

        /// <summary>
        /// 删除配方文件。当前正在使用的配方不允许删（避免把自己删没了）。
        /// </summary>
        public bool Delete(string name)
        {
            if (_current != null && _current.Name == name)
            {
                Log("不能删除当前正在使用的配方", true);
                return false;
            }

            try
            {
                string path = Path.Combine(_dir, name + ".json");
                if (File.Exists(path)) File.Delete(path);

                var r = _recipes.FirstOrDefault(x => x.Name == name);
                if (r != null) _recipes.Remove(r);

                Log($"配方已删除: {name}", false);
                return true;
            }
            catch (Exception ex)
            {
                Log($"配方删除失败: {ex.Message}", true);
                return false;
            }
        }

        private void Log(string msg, bool isError)
        {
            try { OnLog?.Invoke(msg, isError); } catch { }
        }
    }
}