using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading.Tasks;
using XmlWeave;

namespace XmlWeave.PackageTests;

[XmlWeaveRoot]
public class PackageModel
{
    public string Text { get; set; } = "";
    public string? Missing { get; set; }
    public decimal Number { get; set; }
    public List<int?> Values { get; set; } = new();
    public Dictionary<string, string?> Map { get; set; } = new();
}
internal static class Program
{
    private static async Task Main()
    {
        var model = new PackageModel
        {
            Text = "\r\n\t<&>😀", Number = 123.456m, Values = new() { null, 42 },
            Map = new() { ["\r\n"] = null, [""] = "" }
        };
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 128, resumeWriterThreshold: 64));
        Task<PackageModel> reading = PackageModelXmlSerializer.DeserializeAsync(pipe.Reader).AsTask();
        await PackageModelXmlSerializer.SerializeAsync(pipe.Writer, model, new() { FlushThresholdBytes = 64 });
        await pipe.Writer.CompleteAsync();
        var copy = await reading; await pipe.Reader.CompleteAsync();
        if (copy.Text != model.Text || copy.Number != model.Number || copy.Missing != null ||
            copy.Values.Count != 2 || copy.Values[0] != null || copy.Values[1] != 42 || copy.Map["\r\n"] != null || copy.Map[""] != "")
            throw new Exception("Pipeline package round trip failed.");
        pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        await pipe.Writer.WriteAsync("<!DOCTYPE PackageModel><PackageModel/>"u8.ToArray()); await pipe.Writer.CompleteAsync();
        try { await PackageModelXmlSerializer.DeserializeAsync(pipe.Reader); throw new Exception("DTD was accepted."); }
        catch (XmlWeaveException) { }
        finally { await pipe.Reader.CompleteAsync(); }
        Console.WriteLine("XmlWeave Pipelines package consumer passed.");
    }
}
