using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace OpenUtau.App.Controls {
    /// <summary>Displays Markdown as selectable native controls. Never loads link or image targets.</summary>
    public partial class MarkdownView : UserControl {
        static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().DisableHtml().Build();
        public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<MarkdownView, string?>(nameof(Text));
        public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
        string? rendered;

        static MarkdownView() => AffectsMeasure<MarkdownView>(TextProperty);
        public MarkdownView() => InitializeComponent();

        // Defer parsing until layout: hidden branches aren't measured and streamed deltas coalesce.
        protected override Size MeasureOverride(Size availableSize) {
            if (rendered != Text) {
                rendered = Text;
                Body.Children.Clear();
                if (!string.IsNullOrEmpty(rendered)) AddBlocks(Body, Markdown.Parse(rendered, Pipeline));
            }
            return base.MeasureOverride(availableSize);
        }

        void AddBlocks(StackPanel panel, ContainerBlock blocks) {
            foreach (var block in blocks) {
                Control? control = block switch {
                    HeadingBlock heading => Paragraph(heading, heading.Level),
                    ParagraphBlock paragraph => Paragraph(paragraph),
                    CodeBlock code => Frame("code", new SelectableTextBlock { Classes = { "code" }, Text = code.Lines.ToString() }),
                    QuoteBlock quote => Frame("quote", Group(quote)),
                    ListBlock list => List(list),
                    Table table => TableGrid(table),
                    ThematicBreakBlock => Frame("rule"),
                    ContainerBlock container => Group(container),
                    _ => null,
                };
                if (control != null) panel.Children.Add(control);
            }
        }

        static Border Frame(string kind, Control? child = null) => new() { Classes = { kind }, Child = child };

        StackPanel Group(ContainerBlock container) {
            var group = new StackPanel { Spacing = 5 };
            AddBlocks(group, container);
            return group;
        }

        SelectableTextBlock Paragraph(LeafBlock leaf, int heading = 0) {
            var text = new SelectableTextBlock();
            if (heading > 0) {
                text.FontSize = FontSize + (heading == 1 ? 7 : heading == 2 ? 4 : 2);
                text.FontWeight = FontWeight.SemiBold;
            }
            if (leaf.Inline != null) AddInlines(text.Inlines!, leaf.Inline);
            return text;
        }

        static void AddInlines(InlineCollection target, ContainerInline children) {
            foreach (var child in children) {
                switch (child) {
                    case LiteralInline literal: target.Add(new Run(literal.Content.ToString())); break;
                    case HtmlEntityInline entity: target.Add(new Run(entity.Transcoded.ToString())); break;
                    case CodeInline code: target.Add(new Run(code.Content) { Classes = { "code" } }); break;
                    case LineBreakInline br: target.Add(new Run(br.IsHard ? "\n" : " ")); break;
                    case EmphasisInline emphasis:
                        var span = new Span();
                        if (emphasis.DelimiterCount >= 2) span.FontWeight = FontWeight.Bold;
                        if (emphasis.DelimiterCount % 2 == 1) span.FontStyle = FontStyle.Italic;
                        AddInlines(span.Inlines, emphasis);
                        target.Add(span);
                        break;
                    case LinkInline link:
                        AddInlines(target, link);
                        // Keep the address copyable and visible rather than handing it to the shell.
                        if (!string.IsNullOrEmpty(link.Url)) target.Add(new Run($" ({link.Url})"));
                        break;
                    case AutolinkInline auto: target.Add(new Run(auto.Url)); break;
                    case ContainerInline nested: AddInlines(target, nested); break;
                }
            }
        }

        StackPanel List(ListBlock list) {
            var panel = new StackPanel { Spacing = list.IsLoose ? 7 : 3 };
            int.TryParse(list.OrderedStart, CultureInfo.InvariantCulture, out int number);
            foreach (var entry in list) {
                if (entry is not ListItemBlock item) continue;
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 6 };
                row.Children.Add(new TextBlock { Text = list.IsOrdered ? $"{number++}." : "\u2022", MinWidth = 12 });
                var content = Group(item);
                Grid.SetColumn(content, 1);
                row.Children.Add(content);
                panel.Children.Add(row);
            }
            return panel;
        }

        Control TableGrid(Table table) {
            var grid = new Grid();
            foreach (var block in table) {
                if (block is not TableRow row) continue;
                int y = grid.RowDefinitions.Count;
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                for (int x = 0; x < row.Count; x++) {
                    if (row[x] is not TableCell cell) continue;
                    if (grid.ColumnDefinitions.Count == x) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                    var box = Frame("cell", Group(cell));
                    if (row.IsHeader) TextElement.SetFontWeight(box, FontWeight.SemiBold);
                    Grid.SetColumn(box, x);
                    Grid.SetRow(box, y);
                    grid.Children.Add(box);
                }
            }
            // 宽表格保持最小列宽，只在表格内横滑，不影响对话正文的折行和纵向滚动。
            if (grid.ColumnDefinitions.Count <= 2) return grid;
            grid.MinWidth = grid.ColumnDefinitions.Count * 98;
            return new ScrollViewer {
                Content = grid,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            };
        }
    }
}
