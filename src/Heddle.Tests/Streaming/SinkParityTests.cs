using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Heddle;
using Heddle.Data;
using Heddle.Precompiled;
using Heddle.Runtime;
using Xunit;

namespace Heddle.Tests.Streaming
{
    /// <summary>
    /// The three-sink parity property oracle over the runtime backend: every fixture rendered through
    /// {string, TextWriter, IBufferWriter&lt;byte&gt;} must be byte-identical (the byte sink UTF-8-normalized). Covers
    /// raw text, the Html profile (encode proxy), all five formatters, unicode/surrogate content, the chunked-tier
    /// large value, branches, lists, and streamed partials.
    /// </summary>
    public class SinkParityTests
    {
        public class Item
        {
            public string Text { get; set; }
            public bool On { get; set; }
        }

        public class M
        {
            public string Name { get; set; }
            public string Body { get; set; }
            public int Count { get; set; }
            public decimal Price { get; set; }
            public DateTime When { get; set; }
            public Guid Id { get; set; }
            public bool Flag { get; set; }
            public List<Item> Items { get; set; }
        }

        private static M Model() => new M
        {
            Name = "Café — Привет 😀",
            Body = "<script>alert(1)</script> & <b>ok</b>",
            Count = 1234567,
            Price = 1999.95m,
            When = new DateTime(2026, 7, 7, 13, 45, 9, DateTimeKind.Utc),
            Id = Guid.Parse("12345678-90ab-cdef-1234-567890abcdef"),
            Flag = true,
            Items = new List<Item>
            {
                new Item { Text = "α", On = true },
                new Item { Text = "😀", On = false },
                new Item { Text = "<x>", On = true }
            }
        };

        public static TheoryData<string, OutputProfile> Fixtures()
        {
            var data = new TheoryData<string, OutputProfile>();
            data.Add("Hello @(Name)! Body=@(Body) Count=@(Count)", OutputProfile.Text);
            data.Add("<p>@(Body)</p><b>@(Name)</b> n=@(Count)", OutputProfile.Html);
            data.Add("i=@int(Count){{N0}} m=@money(Price){{en-US}} d=@date(When){{yyyy-MM-dd}} t=@time(When){{HH:mm:ss}} g=@guid(Id){{D}} s=@string(Name)", OutputProfile.Text);
            data.Add("i=@int(Count) d=@date(When) t=@time(When) g=@guid(Id)", OutputProfile.Text);
            data.Add("i=@int(Count){{N0}} m=@money(Price){{en-US}} d=@date(When){{yyyy-MM-dd}} g=@guid(Id)", OutputProfile.Html);
            data.Add("Привет @(Name)! 😀 Café — @(Body) 中文 テスト", OutputProfile.Text);
            data.Add("@if(Flag){{yes:@(Name)}}@else(){{no}} | @ifnot(Flag){{off}}", OutputProfile.Text);
            data.Add("@list(Items){{[@(Text)|@if(On){{on}}@else(){{off}}]}}", OutputProfile.Text);
            data.Add("@list(Items){{<li>@(Text)</li>}}", OutputProfile.Html);
            return data;
        }

        [Fact]
        public void SurrogatePairsAcrossWritesAndUnpairedTailsMatchStringEncoding()
        {
            var model = new M { Name = new string('x', 6000) + "\uD83D", Body = "\uDE00" };
            foreach (var doc in new[] { "@raw(Name)@raw(Body)", "@raw(Name)A@raw(Body)", "@raw(Name)",
                "@raw(Name)\uDE00", "\uD83D@raw(Body)", "@raw(Name)\uDE00\uD83D@raw(Body)" })
                SinkTestHarness.AssertThreeSinkParity(doc, model, typeof(M), OutputProfile.Text);
        }

        [Theory]
        [MemberData(nameof(Fixtures))]
        public void RuntimeBackend_ThreeSinksByteIdentical(string document, OutputProfile profile)
        {
            SinkTestHarness.AssertThreeSinkParity(document, Model(), typeof(M), profile);
        }

        [Fact]
        public void LargeChunkedValue_ThreeSinksByteIdentical()
        {
            // Large values (>5461 UTF-16 units) trigger chunked encoding and must remain byte-identical across sinks.
            var big = new string('x', 20000);
            var model = new M { Name = big, Body = new string('Ω', 8000) };
            var doc = "START" + new string('.', 7000) + "@(Name)MID@(Body)END";
            SinkTestHarness.AssertThreeSinkParity(doc, model, typeof(M), OutputProfile.Text);
        }

        [Fact]
        public void StreamedPartial_ThreeSinksByteIdentical()
        {
            // Partial output must interleave byte-identically across sinks in call order.
            var dir = Path.Combine(Path.GetTempPath(), "heddle_sinkpartial_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "child.heddle"), "[child:@(Name) 😀 <x>]");
                var options = new TemplateOptions
                {
                    RootPath = dir + Path.DirectorySeparatorChar,
                    FileNamePostfix = ".heddle",
                    OutputProfile = OutputProfile.Text
                };
                var parent = "BEFORE @partial(){{child}} MIDDLE @partial(){{child}} AFTER";
                var t = new HeddleTemplate(parent, new CompileContext(options, typeof(M)));
                Assert.True(t.CompileResult.Success, t.CompileResult.ToString());
                var model = Model();

                var s = t.Generate(model);
                var sw = new StringWriter();
                t.Generate(model, sw);
                var bw = new TestBufferWriter();
                t.Generate(model, bw);

                Assert.Equal(s, sw.ToString());
                Assert.Equal(Encoding.UTF8.GetBytes(s), bw.ToArray());
                Assert.Contains("[child:", s);
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void NullModel_ThreeSinksByteIdentical()
        {
            SinkTestHarness.AssertThreeSinkParity("static only, no model reads", null, typeof(M), OutputProfile.Text);
        }

        [Fact]
        public void NullWriter_Throws()
        {
            var t = SinkTestHarness.Compile("hi @(Name)", typeof(M), OutputProfile.Text);
            Assert.Throws<ArgumentNullException>(() => t.Generate(Model(), (TextWriter) null));
            Assert.Throws<ArgumentNullException>(() => t.Generate(Model(), (System.Buffers.IBufferWriter<byte>) null));
        }
    }
}
