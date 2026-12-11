# XmlWeave

基于 `System.IO.Pipelines` 和增量源生成器的强类型 UTF-8 XML 序列化库，面向 .NET 10、裁剪和 NativeAOT。核心模型读写无运行时反射、DOM 或全文输入合并。MIT 许可证。

**0.2 是破坏性重构。** 读写统一使用 `PipeReader` / `PipeWriter`，旧版同步、string、Span、Stream 和 XElement API 已移除。

## 设计与分配边界

- 输入按照 `ReadOnlySequence<byte>` 的实际分段解析；UTF-8、实体、属性、CDATA、注释和处理指令都可跨异步输入边界。
- 文本与属性值分块处理；输出达到字节预算后等待 `FlushAsync` 背压，单个巨大值也可以中途暂停。
- 文档累计长度使用 `long`，不要求完整 XML 装进数组，不以 `int.MaxValue` 限制文档总大小。测试实际覆盖超过 2 GiB 的文本读取和输出。
- 源生成器生成同步推进的强类型状态机；异步驱动按批次工作，不为每个节点创建 Task，不将标量装箱后存入通用对象栈。
- 预热后的编码和 token 处理热路径可零额外托管分配。每次会话有固定对象分配；异步 I/O、池未命中、调用者代码和转换器可能分配。不承诺端到端绝对 0 GC。
- 返回完整模型时，对象、string、数组、List、Dictionary 及其扩容仍占内存。需要内存不随文档总大小增长时，使用逐项或文本分块接口，并限制单项及结构元数据大小。
- 池化暂存不是零拷贝承诺。XML 实体解码、UTF-8/UTF-16 转换以及最终 string 物化仍需复制；池也可能分配或保留较大的数组。

## 安装与完整模型读写

需要 .NET SDK 10.0.400 或更新的 10.0 补丁版本；项目目标为 `net10.0`。

```shell
dotnet add package XmlWeave
```

```csharp
using System.IO.Pipelines;
using System.Threading.Tasks;
using XmlWeave;

var pipe = new Pipe();
Task<Book> reading = ReadBookAsync();
Task writing = WriteBookAsync();
await Task.WhenAll(writing, reading);
Console.WriteLine((await reading).Title);

async Task<Book> ReadBookAsync()
{
    Exception? failure = null;
    try { return await BookXmlSerializer.DeserializeAsync(pipe.Reader); }
    catch (Exception error) { failure = error; throw; }
    finally { await pipe.Reader.CompleteAsync(failure); }
}

async Task WriteBookAsync()
{
    Exception? failure = null;
    try
    {
        await BookXmlSerializer.SerializeAsync(pipe.Writer,
            new Book { Id = 42, Title = "中文与 😀 <XML>" });
    }
    catch (Exception error) { failure = error; throw; }
    finally { await pipe.Writer.CompleteAsync(failure); }
}

[XmlWeaveRoot]
public class Book
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
}
```

生成的 `BookXmlSerializer` 与模型同命名空间，无需 `partial`。完整模型读取验证到输入 EOF；写入方必须在文档后完成输入，或由传输协议提供独立文档边界。生产者和消费者必须可以并行推进。

库借用调用者的 pipe，**不会调用其 Complete/CompleteAsync**。成功、异常或取消后均由所有者完成 pipe；`CancellationToken` 可传给所有异步入口。读写失败可能已经消费输入或产生部分输出，不提供原子写入。

Stream 通过 .NET 的适配器接入同一条处理链：

```csharp
var reader = PipeReader.Create(inputStream,
    new StreamPipeReaderOptions(leaveOpen: true));
try
{
    Book book = await BookXmlSerializer.DeserializeAsync(reader,
        cancellationToken: cancellationToken);
}
finally { await reader.CompleteAsync(); }

var writer = PipeWriter.Create(outputStream,
    new StreamPipeWriterOptions(leaveOpen: true));
try { await BookXmlSerializer.SerializeAsync(writer, bookToWrite); }
finally { await writer.CompleteAsync(); }
```

## 集合逐项流式处理

每个根模型均生成以下入口，XML 为 `<Items><Item ...>...</Item>...</Items>`；`containerName` 可以修改最外层名称。它处理根级 Item 序列，不会自动把普通模型内部的 List 变成流式集合。

```csharp
await BookXmlSerializer.SerializeItemsAsync(writer, ProduceBooks(),
    cancellationToken: cancellationToken);

await foreach (Book book in BookXmlSerializer.DeserializeItemsAsync(reader,
    cancellationToken: cancellationToken))
{
    await ProcessBookAsync(book);
}
```

`ProduceBooks()` 返回 `IAsyncEnumerable<Book>`。每一项在自身结束标签后即可交付，无需等待容器结束；结果对象由调用者持有。已交付的项不会因为后续 XML 错误而自动回滚。提前退出枚举会释放解析状态和当前 read，保留尚未消费的 pipe 数据。

## 超大文本

不需要物化 string 时，直接使用文本分块接口。总文本可以超过单个 .NET string/数组的容量：

```csharp
await XmlWeaveSerializer.WriteTextAsync(writer, "Content", ProduceTextChunks(),
    cancellationToken: cancellationToken);

await foreach (ReadOnlyMemory<char> chunk in XmlWeaveSerializer.ReadTextAsync(
    reader, "Content", cancellationToken: cancellationToken))
{
    await ConsumeTextChunkAsync(chunk);
}
```

生产者返回 `IAsyncEnumerable<ReadOnlyMemory<char>>`；写入支持 UTF-16 代理对跨生产者分块。读取返回解码后的文本，**借用块只在下一次 MoveNextAsync 或枚举器 DisposeAsync 前有效**。需要保存时由调用者复制。处理完当前块再请求下一块可以保持受控内存。

低层 `XmlWeaveReader.ReadAsync` 暴露 StartElement、Attribute、AttributeValue、EndAttribute、EndStartElement、Text、EndElement、EndDocument 事件。名称和值均为借用数据；命名空间在 EndStartElement 校验完成。低层 Writer 每次排入文本/字符串属性后，必须先 `await DrainAsync()` 再进行下一个操作，最后 `await FlushAsync()`。直接调用 Writer.Text 的每块 UTF-16 必须完整；需要跨块代理对时使用 WriteTextAsync。

## 可选的多行文本排版（0.2.2）

`XmlWeaveTextFormatter` 为指定的纯文本元素增加 LF、外围空行和逐行缩进，读取时还原展示层，保留正文自身的空白。普通字符串、属性、空值与默认生成器行为不变；库不预设任何业务字段名。

```csharp
var formatter = new XmlWeaveTextFormatter(
    new XmlWeaveTextFormattingOptions(element =>
        element.NamespaceName.Length == 0 && element.Name == "Content")
    {
        IndentChars = "    ",
        SurroundingLineBreaks = 2
    });

await formatter.SerializeAsync(writer, note, NoteXmlSerializer.SerializeAsync,
    cancellationToken: cancellationToken);
Note copy = await formatter.DeserializeAsync(reader, NoteXmlSerializer.DeserializeAsync,
    cancellationToken: cancellationToken);
```

选择器还可读取 `Parent` 和显式列入 `ContextAttributeNames` 的属性，根据上下文决定哪些文本采用块排版；未请求的属性不会为选择器物化。`MaxDepth` 与 `MaxContextAttributeCharacters` 限制活动结构元数据，不限制文档累计长度。

模型生成器与格式化器通过有界 pipe 并行推进，没有整文档缓冲或临时文件。任一阶段失败会取消另一个阶段，并保留最先发生的异常。取消可中断等待中的读取和输出背压。输入、输出 pipe 仍由调用者完成；Stream 适配入口同样保留调用者的流。

格式化写入按块处理正文和属性。还原时只物化当前选中的一个文本值，返回完整模型时结果字符串和集合仍占内存。超过单个 string 容量的原始文本应使用 `ReadTextAsync` / `WriteTextAsync`，不使用需要返回完整字符串的还原接口。

`TransformAsync` 可以只转换 pipe 或 Stream 中的 XML。对于调用者**已经持有**且需要保留注释、命名空间和布局的 XML 树，`Write(Stream, XContainer, ...)` 提供可选适配，不复制或修改输入树；`RestoreText(XElement)` 明确原位还原选中值。核心模型序列化不依赖这些 DOM 适配入口。

## 显式文档适配（0.2.3）

无法直接映射为模型的 XML（例如需要编辑并保留注释的工程文件）可使用 `XmlWeaveDocument`。它集中提供禁止 DTD / 外部实体、不限制文档总长度的 reader/writer、显式树读取与写出、空值标记、文本校验与排版。`ReadElement` / `ReadDocument` 明确返回完整树；`EnumerateElements` 则只物化当前匹配子树。`FormatText` 通过节点复制处理编辑器已有字符串，不构建完整 DOM。`WriteFile` 使用同目录临时流、分块比较和原子替换，内容不变时保留文件时间。

`XmlWeaveStreamSerializer` 负责 Stream 与生成器管线的所有权适配，提供同步兼容和异步入口；它只完成自己创建的管线，保留调用者的流。`XmlWeaveTreeSerializer` 在调用方明确需要树时，通过有界管线连接树与生成模型，避免临时文件或完整 XML 字节缓冲。两者均不改变生成器的默认契约。

0.2.4 增加 `XmlWeaveSeekableAdapter<T>`，供调用方兼容自定义的同步、可定位 Stream codec。暂存流工厂由调用者提供，以便沿用应用目录策略；适配器拥有每次创建的暂存流，负责验证、分块复制和释放。同步回调返回前无法强制中断，因此新代码优先直接使用生成器异步入口。

`XmlWeaveAttributeMap` 支持显式标量属性映射、缺省值、必填属性、未知属性拒绝、有限浮点数、decimal 精度和具名枚举。字段列表、默认值和领域校验由调用者声明；错误类别通过 `XmlWeaveAttributeError` 表达，可提供本地化诊断工厂。它不会反射业务对象。

## 模型契约

- 标量默认映射为属性，复杂对象和集合映射为元素。`[XmlWeaveMember(Name = "id", Representation = XmlWeaveRepresentation.Element)]` 可重命名或改变标量表示，`[XmlWeaveIgnore]` 忽略成员。
- 支持 bool、整数、浮点、decimal、char、DateTime、DateTimeOffset、DateOnly、TimeOnly、TimeSpan、Guid、枚举、nullable、string、嵌套模型、继承、一维数组、List 和 Dictionary。char 和枚举采用数字表示。
- 模型为可访问的非抽象顶级非泛型类，具有可访问无参构造函数及公开可读写字段/属性。readonly、required、init、索引器等成员必须显式忽略，否则产生 XW001。
- 空值元素采用 `urn:xmlweave:null` 命名空间的 `nil="true"` 属性。可空标量属性缺省表示 null；空字符串保留为空值。非空成员、缺失必需成员、重复及未知成员严格拒绝。
- 字典使用 Entry/Key/Value，键为非空标量，拒绝重复键和自定义比较器。顺序采用字典枚举顺序。
- 不支持运行时多态、对象标识保留、接口集合或任意命名空间与模型成员的映射。循环类型可以生成，循环对象图写入拒绝。
- UTF-8 输入允许 BOM；执行 XML 1.0 字符、名称、命名空间、重复扩展属性和结束标签校验。保留 XML 换行规范化及字符引用语义，禁止 DTD 和外部实体。

## 转换器

`[XmlWeaveConverter(typeof(MyConverter))]` 标记的类型使用无中间字符串的标量转换器。输入是已解码的 XML 值，输出由库统一转义；转换器应无状态、线程安全。

```csharp
public class MoneyConverter : IXmlWeaveConverter<Money>
{
    public bool TryFormat(Money value, Span<char> destination, out int written)
        => value.Amount.TryFormat(destination, out written,
            provider: System.Globalization.CultureInfo.InvariantCulture);

    public Money Parse(ReadOnlySpan<char> value)
        => new() { Amount = decimal.Parse(value,
            System.Globalization.CultureInfo.InvariantCulture) };
}
```

转换器标量受 `MaxScalarCharacters` 限制，容量不足应返回 false。巨大自定义内容应通过文本分块接口处理，不能通过增加文档总长度限制消除完整返回值的内存开销。

## 资源限制和格式化

`XmlWeaveOptions` 区分文档总长度、结构元数据、物化结果和传输块大小：

| 选项 | 默认值 | 含义 |
|---|---:|---|
| MaxCharacters | long.MaxValue | 输入/输出 XML 的 UTF-16 字符计数，包含标记和转义 |
| MaxDepth | 64 | 元素嵌套深度 |
| MaxNameCharacters | 1,024 | 单个 XML 名称长度 |
| MaxMetadataCharacters | 65,536 | 当前存活的名称、属性名和命名空间元数据 |
| MaxAttributesPerElement | 256 | 单元素属性数 |
| MaxValueCharacters | int.MaxValue | 物化 string 的字符数，不限制流式文本总量 |
| MaxScalarCharacters | 4,096 | 内置标量及转换器的词法长度 |
| TextChunkCharacters | 4,096 | 解码/编码处理块大小，范围 8–1,048,576 |
| FlushThresholdBytes | 16,384 | 输出提交预算，最小 32 字节 |

物化单值/集合仍受运行时容量及可用内存约束。结构和单项大小受控、下游及时消费时，流式处理内存不随总文档长度增长；池可能保留历史高水位容量。错误位置增量维护；行列数超过 int 范围时饱和到 int.MaxValue，字节位置仍使用 long。

`NewLineOnElements`、`NewLineOnAttributes`、`Indent` 独立控制格式，`IndentChars` 只允许空格/制表符，`NewLineChars` 支持 LF/CRLF/CR。格式化输出计入 MaxCharacters。Flush 阈值为近似预算：一个有上限的标量、名称或缩进操作可能超过它，pipe 本身的阈值和内存池配置也影响实际缓冲量。

## 测试与性能基准

```shell
dotnet test src/XmlWeave.slnx -c Release -p:ContinuousIntegrationBuild=true
dotnet test src/XmlWeave.Tests -c Release --filter "Category!=Large"
dotnet test src/XmlWeave.Tests -c Release --filter "Category=Large"
dotnet run --project src/XmlWeave.Benchmarks -c Release -- --filter "*" --job short --artifacts artifacts/benchmarks
```

完整测试包含真实超过 2 GiB 的读写。`Verify.ps1 -Aot` 验证测试、NuGet 包消费者、裁剪和 NativeAOT；`-Benchmarks` 可额外运行短基准。

BenchmarkDotNet 覆盖小模型、1 MiB 字符串、token 解析、集合逐项读写、16 MiB 文本读写，以及 ASCII、中文/emoji 密集和转义密集文本，并提供 XmlReader/XmlWriter 参考实现。分配测量区分固定会话开销、热路径分配和结果数据。基准采用内存输入与丢弃输出，网络、磁盘和真实异步挂起需结合应用另测。详见 [性能记录](docs/performance.md)。
