# C# 与 .NET 全语言完整权威知识库（基础至 C# 12–14 / .NET 8–10）

## C# 类型系统、值类型与引用类型、可空性
- **值类型（栈/内联分配，按值拷贝）**：`int`/`long`/`double`/`decimal`（金融高精度）、`bool`/`char`、`struct`、`enum`、值元组 `(int Id, string Name)`。
- **引用类型（托管堆分配，按引用传递）**：`class`、`interface`、`delegate`、`string`（不可变）、数组、`record class`。
- **装箱与拆箱（Boxing/Unboxing）**：值类型转为 `object` 或接口会触发堆分配，热点代码用泛型 `<T>` 彻底避免装箱。
- **可空引用类型（NRT）**：开启 `<Nullable>enable</Nullable>`，区分 `string`（非空）与 `string?`（可空），配合 `?.`、`??`、`??=` 根治 `NullReferenceException`。
- **参数传递**：`ref`（双向引用）、`out`（方法内必赋值）、`in`（只读引用防大结构体拷贝）、`params`（可变参数）。

## C# 流程控制与现代模式匹配
- **现代 `switch` 表达式**：简洁且编译器检查穷尽性，支持类型模式、关系模式、逻辑模式（`and`/`or`/`not`）、属性模式与列表模式：
```csharp
string desc = obj switch
{
    null => "空",
    int n and > 0 and < 100 => $"正两位数 {n}",
    User { Age: >= 18, Name: var name } => $"成年人 {name}",
    [var first, .., var last] => $"首 {first} 尾 {last}",
    _ => "其他"
};
```

## C# 面向对象完整体系与 Record
- **访问修饰符**：`public`、`private`、`protected`、`internal`（同程序集）、`protected internal`、`private protected`、`file`（C# 11 仅当前文件可见）。
- **多态机制**：基类标记 `virtual`/`abstract`，派生类用 `override` 重写（`new` 仅为隐藏而非多态）；禁止继承用 `sealed`。
- **接口与抽象类**：类单继承、接口多实现；C# 8+ 支持接口默认实现方法；优先组合与接口隔离。
- **`record` 与 `init`/`required`**：不可变数据模型首选 `public record UserDto(int Id, string Name);`，自动生成值相等比较、解构与 `with` 拷贝；对象初始化必填属性用 `public required string Title { get; init; }`。

## C# 泛型、约束与协变/逆变
- **泛型约束**：`where T : class` / `struct` / `notnull` / `unmanaged` / `new()` / `IBaseInterface`。
- **协变 `out` 与逆变 `in`**（仅限接口与委托）：
  - `IEnumerable<out T>` 协变：`T` 仅作返回值，`IEnumerable<Dog>` 可赋给 `IEnumerable<Animal>`。
  - `IComparer<in T>` / `Action<in T>` 逆变：`T` 仅作输入参数，`Action<Animal>` 可赋给 `Action<Dog>`。

## C# 委托、事件（Event）与 Lambda 完整范式
- **内置泛型委托优先**：`Action<T>`（无返回）、`Func<T, TResult>`（有返回）、`Predicate<T>`（返回 `bool`）。
- **标准线程安全事件范式**：
```csharp
public sealed class TempEventArgs(double temp, double threshold) : EventArgs
{
    public double Temperature { get; } = temp;
    public double Threshold { get; } = threshold;
}

public class Thermostat(double highThreshold)
{
    public event EventHandler<TempEventArgs>? TooHot;
    public void Check(double temp)
    {
        if (temp > highThreshold)
            TooHot?.Invoke(this, new TempEventArgs(temp, highThreshold));
    }
}
```
- **防坑铁律**：短命订阅者销毁前必须退订 `-=` 防内存泄漏；`for` 循环内 Lambda 捕获循环变量前需拷贝局部临时变量 `int copy = i;`。

## C# 集合框架与 LINQ 完整体系
- **常用集合**：`List<T>`（动态数组）、`Dictionary<K,V>`（`O(1)` 哈希表）、`HashSet<T>`、`Queue<T>`、`Stack<T>`、`PriorityQueue<T,P>`（.NET 6+ 最小堆）；多线程安全用 `ConcurrentDictionary`/`ConcurrentQueue`/`ImmutableList`。
- **LINQ 延迟执行与常用操作**：`Where`、`Select`、`SelectMany`（展平）、`OrderBy`/`ThenBy`、`GroupBy`、`Join`、`FirstOrDefault`、`Any`/`All`、`Aggregate`、`DistinctBy`/`Chunk`（.NET 6+）。
- **避免重复枚举**：`IEnumerable<T>` 每次遍历都会重算，多次使用前先 `.ToList()` 或 `.ToArray()`。

## C# 异步（async/await）与多线程并发全解
- **三大防死锁与防崩铁律**：
  1. 绝不在 UI/ASP.NET 线程调 `.Result` 或 `.Wait()`，全程 `async/await` 到底。
  2. 除顶层事件处理器外严禁 `async void`，一律返回 `Task` / `Task<T>` / `ValueTask<T>`（热路径减少堆分配）。
  3. 底层类库加 `.ConfigureAwait(false)`，所有长任务透传 `CancellationToken`。
- **并发原语**：互斥锁用 `System.Threading.Lock`（.NET 9+）或 `lock(obj)`；异步限流用 `SemaphoreSlim`；生产者-消费者首选 `System.Threading.Channels.Channel<T>`；批量并发用 `await Task.WhenAll(tasks)`；CPU 并行循环用 `Parallel.ForEach` / `Parallel.ForEachAsync`。

## C# 内存管理、GC、IDisposable 与 Span<T>
- **托管堆与分代 GC**：分 Gen0（短命对象高频快速回收）、Gen1、Gen2（长命对象）及 LOH（≥85KB 大对象堆）；减少 Gen2/LOH 分配是核心优化目标。
- **非托管资源释放**：实现 `IDisposable` / `IAsyncDisposable` 的对象（文件流、`HttpResponseMessage`、数据库连接、GDI+ 画刷位图）一律用 `using var x = ...;` 或 `await using`。
- **零分配切片 `Span<T>` / `ReadOnlySpan<char>`**：`ref struct` 仅活在栈上，解析文本/二进制协议无需分配临时子串，吞吐提升数倍；跨异步方法用 `Memory<T>`。

## C# 反射、特性、表达式树与源生成器
- **反射（`System.Reflection`）**：运行时读取 `Type`/`MethodInfo`/`PropertyInfo` 与自定义 `Attribute`；性能敏感路径应缓存委托或改用**源生成器（Source Generators）**在编译期生成零反射代码（如 `System.Text.Json` 源生成、`[GeneratedRegex]`、`CommunityToolkit.Mvvm`）。
- **表达式树 `Expression<Func<T, bool>>`**：将 Lambda 编译为 AST 数据结构，供 EF Core 翻译为精确 SQL。

## C# IO、JSON、网络与编码
- **JSON 序列化**：首选内置 `System.Text.Json.JsonSerializer`，保留中文配 `Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping`。
- **正确使用 `HttpClient`**：禁止每次请求 `new HttpClient()`（会导致 `TIME_WAIT` 端口耗尽），应用单例复用或注入 `IHttpClientFactory`。
- **字符串拼接**：循环内一律用 `StringBuilder` 或 `string.Create`。

## C# 12–14 & .NET 8–10 最新特性全览
- **C# 12 / .NET 8**：主构造函数 `class Svc(ILogger log)`、集合表达式 `int[] a = [1, 2, ..other]`、默认 Lambda 参数、内联数组。
- **C# 13 / .NET 9**：`params ReadOnlySpan<T>` 零分配可变参数、`System.Threading.Lock` 轻量锁、`\e` 转义字符、索引器对象初始化 `[^1] = 0`。
- **C# 14 / .NET 10**：`field` 半自动属性关键字（`set => field = value.Trim();`）、空条件赋值 `user?.Name = "A";`、`extension` 扩展成员语法、`nameof(List<>)` 未绑定泛型支持。

## C# ASP.NET Core / EF Core / WinForms / WPF 与高频报错
- **EF Core 性能铁律**：只读查询加 `.AsNoTracking()`；防 N+1 用 `.Include()` 或 `.Select()` 投影；批量删改用 `ExecuteDeleteAsync()` / `ExecuteUpdateAsync()`。
- **依赖注入生命周期**：`Singleton` 绝不可直接注入 `Scoped`（如 `DbContext`），应通过 `IServiceScopeFactory` 按需创建作用域。
- **WinForms 跨线程 UI**：后台更新控件必查 `if (InvokeRequired) { BeginInvoke(...); return; }`，关闭窗口回调前查 `if (IsDisposed) return;`。
- **高频报错**：`CS1056`（旧版 .NET 4.0 `csc.exe` 不认识 `$"..."`）；`CS0103`/`CS0246`（缺 `using` 或引用）；`Collection was modified`（`foreach` 中增删集合，改倒序 `for` 或 `.ToList()`）。
- **SQL Server（`SqlConnection`）连接字符串铁律**：SQL Server **严禁**写 MySQL 风格的 `Port=1433;`（必报 `不支持关键字: "port"`）。命名实例直接写 `Server=主机名\SQLEXPRESS;Database=master;Integrated Security=True;TrustServerCertificate=True;`；如需显式端口必须用英文逗号 `Server=主机名,1433;`。
- **`.NET Framework` `string.Split` 防 `CS1503` 铁律**：在传统 Visual Studio / `.NET Framework` 项目中，**严禁**写 `input.Split(' ', StringSplitOptions.RemoveEmptyEntries)`（必报 `CS1503: 参数 2: 无法从 "System.StringSplitOptions" 转换为 "char"`），必须使用数组重载：`input.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)`。


## C# 控制台计算器标准模板：支持括号与运算符优先级（无外部库）
- 常见坑点：C# 的 `string` **没有** `IsNumber()` 方法，请用 `double.TryParse` 或 `char.IsDigit`；支持括号与优先级的最简零依赖方案是 `System.Data.DataTable.Compute(expr, "")`，兼容 C# 5.0 与 .NET 8，务必包含完整 `using`、`class` 与 `Main()`。
```csharp
using System;
using System.Data;
class Calculator
{
    static void Main()
    {
        Console.WriteLine("=== 交互计算器（输入 quit 退出）===");
        DataTable dt = new DataTable();
        while (true)
        {
            Console.Write("请输入算式: ");
            string line = Console.ReadLine();
            if (line == null || line.Trim().ToLower() == "quit") break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                object val = dt.Compute(line, "");
                Console.WriteLine("结果: " + Convert.ToDouble(val));
            }
            catch (Exception ex) { Console.WriteLine("错误: " + ex.Message); }
        }
    }
}
```

## C# WinForms 桌面窗体标准模板：计算器 / 计数器单文件可运行
- 关键点：必须引用 `System.Drawing` 和 `System.Windows.Forms`，入口加 `[STAThread]` 并调用 `Application.Run(new DemoForm())`。
```csharp
using System;
using System.Drawing;
using System.Windows.Forms;
class CounterForm : Form
{
    private int count;
    private Label lbl;
    public CounterForm()
    {
        Text = "C# 计数器"; Size = new Size(280, 160); StartPosition = FormStartPosition.CenterScreen;
        lbl = new Label { Text = "0", Dock = DockStyle.Top, Height = 55, Font = new Font("Microsoft YaHei", 20f), TextAlign = ContentAlignment.MiddleCenter };
        Button btnAdd = new Button { Text = "+1", Left = 50, Top = 70, Width = 75, Height = 34 };
        Button btnSub = new Button { Text = "-1", Left = 140, Top = 70, Width = 75, Height = 34 };
        btnAdd.Click += (s, e) => { count++; lbl.Text = count.ToString(); };
        btnSub.Click += (s, e) => { count--; lbl.Text = count.ToString(); };
        Controls.Add(lbl); Controls.Add(btnAdd); Controls.Add(btnSub);
    }
    [STAThread] static void Main() { Application.EnableVisualStyles(); Application.Run(new CounterForm()); }
}
```

## C# 课堂机试高频模板：多态 Shape、学生成绩 LINQ 管理与二维矩阵
- 关键点：抽象类用 `abstract class` + `override`；学生成绩排序用 `list.OrderByDescending(s => s.Score)`（必须 `using System.Linq;`）；二维数组行列长度分别用 `m.GetLength(0)` 和 `m.GetLength(1)`。
```csharp
using System;
using System.Collections.Generic;
using System.Linq;
class Student { public string Name; public int Score; }
class ExamDemo
{
    static void Main()
    {
        var list = new List<Student> { new Student { Name = "张三", Score = 88 }, new Student { Name = "李四", Score = 95 } };
        foreach (var s in list.OrderByDescending(x => x.Score))
            Console.WriteLine(s.Name + ": " + s.Score);
    }
}
```
