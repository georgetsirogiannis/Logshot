using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Platform;
using Logshot.Models;
using Logshot.Services;
using Logshot.ViewModels;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Logshot.Desktop.Services;

public class PdfExportService : IPdfExportService
{
    public bool IsSupported => true;

    private const float VoidedRowHeight = 16f;
    private const float VoidedRollChangeRowHeight = 24f;
    private static bool _isInitialized = false;

    private static void EnsureInitialized()
    {
        if (_isInitialized) return;
        _isInitialized = true;

        QuestPDF.Settings.License = LicenseType.Community;

        try
        {
            using var fontStream = AssetLoader.Open(new Uri("avares://Logshot/Assets/Fonts/RobotoCondensed-VariableFont_wght.ttf"));
            QuestPDF.Drawing.FontManager.RegisterFont(fontStream);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to load Roboto Condensed for PDF: {ex.Message}");
        }
    }

    private const string CrossHatchSvg =
        "<svg viewBox='0 0 400 100' preserveAspectRatio='none' xmlns='http://www.w3.org/2000/svg'>" +
        "<defs>" +
        "<pattern id='hatch' width='12' height='12' patternUnits='userSpaceOnUse'>" +
        "<path d='M0 12L12 0M0 0L12 12' stroke='#888888' stroke-width='0.6'/>" +
        "</pattern>" +
        "</defs>" +
        "<rect width='100%' height='100%' fill='url(#hatch)'/>" +
        "</svg>";

    private const string CircledTakeSvg =
        "<svg viewBox='0 0 36 36' preserveAspectRatio='xMidYMid meet' xmlns='http://www.w3.org/2000/svg'>" +
        "<circle cx='18' cy='18' r='14' fill='none' stroke='black' stroke-width='1.5'/>" +
        "</svg>";

    private const string FailedTakeSvg =
        "<svg viewBox='0 0 36 36' preserveAspectRatio='xMidYMid meet' xmlns='http://www.w3.org/2000/svg'>" +
        "<line x1='8' y1='8' x2='28' y2='28' stroke='#B3B3B3' stroke-width='1.5'/>" +
        "<line x1='28' y1='8' x2='8' y2='28' stroke='#B3B3B3' stroke-width='1.5'/>" +
        "</svg>";

    private static string FormatText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Replace("-->", "→");
    }

    private static void RenderNotesText(IContainer container, string? value, float fontSize)
    {
        container.Column(column =>
        {
            foreach (var rawLine in (value ?? string.Empty).Replace("\r", string.Empty).Split('\n'))
            {
                string trimmedLine = rawLine.TrimStart();

                if (trimmedLine.StartsWith("• ", StringComparison.Ordinal) || trimmedLine.StartsWith("- ", StringComparison.Ordinal))
                {
                    string bulletText = trimmedLine[2..];
                    column.Item().Row(row =>
                    {
                        row.ConstantItem(10).AlignTop().Text(t => t.Span("•").FontSize(fontSize));
                        row.RelativeItem().Text(t => t.Span(FormatText(bulletText)).FontSize(fontSize));
                    });
                }
                else
                {
                    column.Item().Text(t => t.Span(FormatText(rawLine)).FontSize(fontSize));
                }
            }
        });
    }

    public Task GeneratePdfAsync(ProjectViewModel project, DayViewModel day, Stream stream)
    {
        EnsureInitialized();

        day.UpdateRowVisibilities();

        var takes = day.Takes?.ToList() ?? new List<TakeViewModel>();
        var forcedRepeatIndices = ResolveForcedRepeatRowIndices(project, day, takes);

        BuildDocument(project, day, takes, forcedRepeatIndices, rowPages: null)
            .GeneratePdf(stream);

        return Task.CompletedTask;
    }

    private HashSet<int> ResolveForcedRepeatRowIndices(ProjectViewModel project, DayViewModel day, IReadOnlyList<TakeViewModel> takes)
    {
        var forcedRepeatIndices = new HashSet<int>();
        if (takes.Count == 0)
            return forcedRepeatIndices;

        int maxPasses = Math.Min(10, takes.Count + 1);
        for (int pass = 0; pass < maxPasses; pass++)
        {
            var rowPages = new int[takes.Count];
            BuildDocument(project, day, takes, forcedRepeatIndices, rowPages)
                .GeneratePdf(Stream.Null);

            var nextForced = new HashSet<int>();
            var seenPages = new HashSet<int> { 1 };

            for (int i = 0; i < takes.Count; i++)
            {
                var take = takes[i];
                if (take.HasVoidedCameras || take.IsSoundOnlyRow || take.IsEmptyRow)
                    continue;

                int page = rowPages[i];
                if (page > 1 && seenPages.Add(page))
                {
                    nextForced.Add(i);
                }
            }

            if (nextForced.SetEquals(forcedRepeatIndices))
            {
                return nextForced;
            }

            forcedRepeatIndices = nextForced;
        }

        return forcedRepeatIndices;
    }

    private IDocument BuildDocument(
        ProjectViewModel project,
        DayViewModel day,
        IReadOnlyList<TakeViewModel> takes,
        HashSet<int> forcedRepeatIndices,
        int[]? rowPages)
    {
        return Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4.Portrait());
                page.Margin(1, Unit.Centimetre);
                page.PageColor(Colors.White);

                page.DefaultTextStyle(x => x.FontFamily("Roboto Condensed").FontSize(8.5f).FontColor(Colors.Black));

                page.Header().Element(c => ComposeHeader(c, project, day));
                page.Content().Element(c => ComposeContent(c, project, day, takes, forcedRepeatIndices, rowPages));
            });
        });
    }

    private void ComposeHeader(IContainer container, ProjectViewModel project, DayViewModel day)
    {
        container.PaddingBottom(8).Column(column =>
        {
            string projectName = FormatText(project.Name)?.ToUpper() ?? "UNTITLED PROJECT";
            column.Item().AlignCenter().Text(text =>
            {
                text.Span($"{projectName} - ΔΕΛΤΙΟ ΛΗΨΕΩΝ").FontSize(14).Bold();
            });

            column.Item().PaddingTop(8).PaddingHorizontal(40).AlignCenter().Text(t =>
            {
                t.DefaultTextStyle(x => x.FontSize(7.5f).Italic());

                // Director
                t.Span("ΣΚΗΝΟΘΕΣΙΑ: ").SemiBold();
                t.Span(FormatText(project.Director ?? ""));

                // Separator
                t.Span("       •       ").SemiBold();

                // Production
                t.Span("ΠΑΡΑΓΩΓΗ: ").SemiBold();
                t.Span(FormatText(project.ProductionCompany ?? ""));

                // Separator
                t.Span("       •       ").SemiBold();

                // DOP
                t.Span("ΔΙΕΥΘΥΝΣΗ ΦΩΤΟΓΡΑΦΙΑΣ: ").SemiBold();
                t.Span(FormatText(project.Dop ?? ""));
            });

            column.Item().PaddingTop(16).Border(0.5f).BorderColor(Colors.Grey.Lighten1)
                      .Background(Colors.Grey.Lighten4).PaddingHorizontal(12).PaddingVertical(6).Row(row =>
                      {
                          row.RelativeItem(1).AlignLeft().Text(t =>
                          {
                              t.Span("ΗΜΕΡΟΜΗΝΙΑ: ").FontSize(10).SemiBold();
                              t.Span(day.CalendarDate.ToString("dd/MM/yyyy")).FontSize(10);
                          });
                          row.RelativeItem(1).AlignCenter().Text(t =>
                          {
                              t.Span("ΗΜΕΡΑ ΓΥΡΙΣΜΑΤΟΣ: ").FontSize(10).SemiBold();
                              t.Span(FormatText(day.ShootDayNumber?.ToString() ?? "")).FontSize(10);
                          });
                          row.RelativeItem(1).AlignRight().Text(t =>
                          {
                              t.Span("ΣΕΛΙΔΑ: ").FontSize(10).SemiBold();
                              t.CurrentPageNumber().FontSize(10);
                              t.Span(" / ").FontSize(10);
                              t.TotalPages().FontSize(10);
                          });
                      });

            // General Notes - only on first page
            if (!string.IsNullOrWhiteSpace(day.GeneralNotes))
            {
                column.Item().ShowIf(x => x.PageNumber == 1).PaddingTop(4).Border(0.5f).BorderColor(Colors.Grey.Lighten1)
                      .Background(Colors.Grey.Lighten5).Padding(6).Column(notesColumn =>
                      {
                          notesColumn.Item().Text(t => t.Span("ΠΑΡΑΤΗΡΗΣΕΙΣ ΗΜΕΡΑΣ:").Bold().FontSize(8f));
                          notesColumn.Item().Element(c => RenderNotesText(c, day.GeneralNotes, 8f));
                      });
            }
        });
    }

    private void ComposeContent(
        IContainer container,
        ProjectViewModel project,
        DayViewModel day,
        IReadOnlyList<TakeViewModel> takes,
        HashSet<int> forcedRepeatIndices,
        int[]? rowPages)
    {
        var extraCameras = day.ExtraActiveCameras?.ToList() ?? new();
        int extraCount = extraCameras.Count;
        int totalColumnsCount = 2 + extraCount + 6;

        container.Column(column =>
        {
            column.Item().Table(table =>
            {
                table.ColumnsDefinition(columns =>
                {
                    if (extraCount == 0)
                    {
                        columns.RelativeColumn(12.5f);
                        columns.RelativeColumn(12.5f);
                        columns.RelativeColumn(11.0f);
                        columns.RelativeColumn(4.5f);
                        columns.RelativeColumn(6.25f);
                        columns.RelativeColumn(6.25f);
                        columns.RelativeColumn(6.25f);
                        columns.RelativeColumn(40.75f);
                    }
                    else if (extraCount == 1)
                    {
                        columns.RelativeColumn(11.11f);
                        columns.RelativeColumn(11.11f);
                        columns.RelativeColumn(11.11f);
                        columns.RelativeColumn(9.78f);
                        columns.RelativeColumn(4.00f);
                        columns.RelativeColumn(5.56f);
                        columns.RelativeColumn(5.56f);
                        columns.RelativeColumn(5.56f);
                        columns.RelativeColumn(36.22f);
                    }
                    else
                    {
                        float totalUnits = 8f + extraCount;
                        float camWeight = 1.0f / totalUnits * 100f;
                        columns.RelativeColumn(camWeight);
                        columns.RelativeColumn(camWeight);
                        foreach (var _ in extraCameras) columns.RelativeColumn(camWeight);
                        columns.RelativeColumn(0.88f / totalUnits * 100f);
                        columns.RelativeColumn(0.36f / totalUnits * 100f);
                        columns.RelativeColumn(0.50f / totalUnits * 100f);
                        columns.RelativeColumn(0.50f / totalUnits * 100f);
                        columns.RelativeColumn(0.50f / totalUnits * 100f);
                        columns.RelativeColumn(3.26f / totalUnits * 100f);
                    }
                });

                table.Header(header =>
                {
                    header.Cell().Element(HeaderStyle).Text(t => t.Span("CAM A").Bold().FontColor(Colors.White));
                    header.Cell().Element(HeaderStyle).Text(t => t.Span("CAM B").Bold().FontColor(Colors.White));
                    foreach (var cam in extraCameras)
                    {
                        header.Cell().Element(HeaderStyle).Text(t => t.Span(cam).Bold().FontColor(Colors.White));
                    }
                    header.Cell().Element(HeaderStyle).Text(t => t.Span("SOUND").Bold().FontColor(Colors.White));
                    header.Cell().Element(HeaderStyle).Text(t => t.Span("ΕΠ").Bold().FontColor(Colors.White));
                    header.Cell().Element(HeaderStyle).Text(t => t.Span("ΣΚ").Bold().FontColor(Colors.White));
                    header.Cell().Element(HeaderStyle).Text(t => t.Span("ΠΛΑΝΟ").Bold().FontColor(Colors.White));
                    header.Cell().Element(HeaderStyle).Text(t => t.Span("ΛΗΨΗ").Bold().FontColor(Colors.White));
                    header.Cell().Element(NotesHeaderStyle).Text(t => t.Span("ΠΑΡΑΤΗΡΗΣΕΙΣ").Bold().FontColor(Colors.White));

                    IContainer HeaderStyle(IContainer c) => c.Background("#505050").Border(0.5f).BorderColor(Colors.Black).PaddingVertical(3).PaddingHorizontal(2).AlignCenter().AlignMiddle();
                    IContainer NotesHeaderStyle(IContainer c) => c.Background("#505050").Border(0.5f).BorderColor(Colors.Black).PaddingVertical(3).PaddingHorizontal(6).AlignLeft().AlignMiddle();
                });

                if (takes.Count > 0)
                {
                    for (int rowIndex = 0; rowIndex < takes.Count; rowIndex++)
                    {
                        var take = takes[rowIndex];
                        bool forceRepeat = forcedRepeatIndices.Contains(rowIndex);

                        if (take.IsGroupStart)
                        {
                            table.Cell().ColumnSpan((uint)totalColumnsCount)
                                .Height(1f).Background(Colors.Black);
                        }

                        RenderCameraCell(table.Cell().Element(c => ApplyCellBorderStyle(c, take)), take,
                            cameraLabel: "CAM A", showRoll: take.ShowCamARoll, rollVal: take.CamARoll,
                            isNoRoll: take.IsCamANoRoll, isVoided: take.IsCamAVoided,
                            isRollChangeMarked: take.IsCamARollChangeMarked, rollNumber: take.CamARollNumber);

                        RenderCameraCell(table.Cell().Element(c => ApplyCellBorderStyle(c, take)), take,
                            cameraLabel: "CAM B", showRoll: take.ShowCamBRoll, rollVal: take.CamBRoll,
                            isNoRoll: take.IsCamBNoRoll, isVoided: take.IsCamBVoided,
                            isRollChangeMarked: take.IsCamBRollChangeMarked, rollNumber: take.CamBRollNumber);

                        foreach (var camLabel in extraCameras)
                        {
                            var extraCell = take.ExtraCameraRolls?.FirstOrDefault(c => c.Label == camLabel);
                            RenderCameraCell(table.Cell().Element(c => ApplyCellBorderStyle(c, take)), take,
                                cameraLabel: camLabel, showRoll: extraCell?.ShowRoll ?? true,
                                rollVal: extraCell?.Roll ?? "",
                                isNoRoll: extraCell?.IsNoRoll ?? false,
                                isVoided: extraCell?.IsVoided ?? false,
                                isRollChangeMarked: extraCell?.IsRollChangeMarked ?? false,
                                rollNumber: extraCell?.RollNumber ?? "");
                        }

                        RenderSoundCell(table.Cell().Element(c => ApplyCellBorderStyle(c, take)), take);

                        IContainer epCellContainer = table.Cell();
                        if (rowPages != null)
                        {
                            int capturedIndex = rowIndex;
                            epCellContainer = epCellContainer.ShowIf(ctx =>
                            {
                                rowPages[capturedIndex] = ctx.PageNumber;
                                return true;
                            });
                        }

                        RenderEpisodeCell(epCellContainer.Element(c => ApplyCellBorderStyle(c, take)), take, forceRepeat);
                        RenderSceneCell(table.Cell().Element(c => ApplyCellBorderStyle(c, take)), take, forceRepeat);
                        RenderShotCell(table.Cell().Element(c => ApplyCellBorderStyle(c, take)), take, forceRepeat);
                        RenderTakeCell(table.Cell().Element(c => ApplyCellBorderStyle(c, take)), take);
                        RenderNotesCell(table.Cell().Element(c => ApplyCellBorderStyle(c, take)), take);
                    }
                }
                else
                {
                    table.Cell().ColumnSpan((uint)totalColumnsCount)
                         .Element(c => c.Border(0.5f).BorderColor(Colors.Black).MinHeight(54).Padding(10).AlignCenter().AlignMiddle())
                         .Text(t => t.Span("Δεν υπάρχουν λήψεις για αυτή την ημέρα.").Italic().FontColor(Colors.Grey.Medium));
                }
            });

            if (day.IsFinalized && takes.Count > 0)
            {
                column.Item().BorderTop(0).Border(0.5f).BorderColor(Colors.Black).Background(Colors.White)
                      .PaddingVertical(6).AlignCenter().AlignMiddle()
                      .Text(FormatText($"— END DAY {day.ShootDayNumber} —")).FontSize(11f).Bold().LetterSpacing(0.15f);
            }
        });
    }

    private IContainer ApplyCellBorderStyle(IContainer container, TakeViewModel take)
    {
        var c = container
            .BorderLeft(0.5f)
            .BorderRight(0.5f)
            .BorderBottom(0.5f)
            .BorderTop(0.5f)
            .BorderColor(Colors.Black);

        if (take.HasVoidedCameras)
        {
            return c.Height(GetVoidedRowHeight(take));
        }

        return c.MinHeight(40f).Padding(2);
    }

    private static float GetVoidedRowHeight(TakeViewModel take)
    {
        bool hasVoidedRollChange =
            (take.IsCamAVoided && take.IsCamARollChangeMarked && !string.IsNullOrWhiteSpace(take.CamARollNumber)) ||
            (take.IsCamBVoided && take.IsCamBRollChangeMarked && !string.IsNullOrWhiteSpace(take.CamBRollNumber)) ||
            (take.ExtraCameraRolls?.Any(camera => camera.IsVoided && camera.IsRollChangeMarked && !string.IsNullOrWhiteSpace(camera.RollNumber)) ?? false);

        return hasVoidedRollChange ? VoidedRollChangeRowHeight : VoidedRowHeight;
    }

    private static void RenderCrossStitchCell(IContainer cell, float targetHeight)
    {
        cell.Height(targetHeight).Svg(size =>
        {
            if (float.IsNaN(size.Width) || float.IsInfinity(size.Width) || size.Width <= 0.1f ||
                float.IsNaN(size.Height) || float.IsInfinity(size.Height) || size.Height <= 0.1f)
            {
                return "<svg viewBox='0 0 1 1' xmlns='http://www.w3.org/2000/svg'></svg>";
            }

            float w = size.Width;
            float h = size.Height;
            float step = 8f;

            var sb = new StringBuilder();
            sb.Append($"<svg viewBox='0 0 {w.ToString(CultureInfo.InvariantCulture)} {h.ToString(CultureInfo.InvariantCulture)}' xmlns='http://www.w3.org/2000/svg'>");

            for (float c = -h; c <= w; c += step)
            {
                float x1 = c >= 0 ? c : 0;
                float y1 = c >= 0 ? 0 : -c;

                float x2 = (c + h) <= w ? (c + h) : w;
                float y2 = (c + h) <= w ? h : (w - c);

                if (x2 > x1 && y2 > y1)
                {
                    sb.Append($"<line x1='{x1.ToString(CultureInfo.InvariantCulture)}' y1='{y1.ToString(CultureInfo.InvariantCulture)}' x2='{x2.ToString(CultureInfo.InvariantCulture)}' y2='{y2.ToString(CultureInfo.InvariantCulture)}' stroke='#888888' stroke-width='0.5'/>");
                }
            }

            for (float c = 0; c <= w + h; c += step)
            {
                float x1 = c <= w ? c : w;
                float y1 = c <= w ? 0 : (c - w);

                float x2 = (c - h) >= 0 ? (c - h) : 0;
                float y2 = (c - h) >= 0 ? h : c;

                if (x1 > x2 && y2 > y1)
                {
                    sb.Append($"<line x1='{x1.ToString(CultureInfo.InvariantCulture)}' y1='{y1.ToString(CultureInfo.InvariantCulture)}' x2='{x2.ToString(CultureInfo.InvariantCulture)}' y2='{y2.ToString(CultureInfo.InvariantCulture)}' stroke='#888888' stroke-width='0.5'/>");
                }
            }

            sb.Append("</svg>");
            return sb.ToString();
        });
    }

    private static void RenderNoRollCell(IContainer cell, float targetHeight)
    {
        cell.Height(targetHeight).Svg(size =>
        {
            if (float.IsNaN(size.Width) || float.IsInfinity(size.Width) || size.Width <= 0.1f ||
                float.IsNaN(size.Height) || float.IsInfinity(size.Height) || size.Height <= 0.1f)
            {
                return "<svg viewBox='0 0 1 1' xmlns='http://www.w3.org/2000/svg'></svg>";
            }

            float w = size.Width;
            float h = size.Height;

            return $"<svg viewBox='0 0 {w.ToString(CultureInfo.InvariantCulture)} {h.ToString(CultureInfo.InvariantCulture)}' xmlns='http://www.w3.org/2000/svg'>" +
                   $"<line x1='{w.ToString(CultureInfo.InvariantCulture)}' y1='0' x2='0' y2='{h.ToString(CultureInfo.InvariantCulture)}' stroke='black' stroke-width='0.75'/>" +
                   "</svg>";
        });
    }

    private void RenderCameraCell(IContainer cell, TakeViewModel take, string cameraLabel, bool showRoll, string rollVal, bool isNoRoll, bool isVoided, bool isRollChangeMarked, string rollNumber)
    {
        if (take.HasVoidedCameras)
        {
            if (isVoided)
            {
                if (isRollChangeMarked && !string.IsNullOrWhiteSpace(rollNumber))
                {
                    cell.PaddingHorizontal(1).Layers(layers =>
                    {
                        layers.PrimaryLayer().AlignBottom().PaddingBottom(1)
                            .AlignCenter().Text(take.GetVoidedClipDisplayText(cameraLabel)).Bold().FontSize(7f).FontColor(Colors.Red.Medium);
                        layers.Layer().AlignTop().PaddingTop(1)
                            .AlignCenter().Text(FormatText(rollNumber)).Bold().Underline().FontSize(7f);
                    });
                }
                else
                {
                    cell.Padding(1).AlignCenter().AlignMiddle()
                        .Text(take.GetVoidedClipDisplayText(cameraLabel)).Bold().FontSize(7f).FontColor(Colors.Red.Medium);
                }
            }
            else if (isRollChangeMarked && !string.IsNullOrWhiteSpace(rollNumber))
            {
                cell.Layers(layers =>
                {
                    layers.PrimaryLayer().Element(c =>
                    {
                        if (isNoRoll)
                        {
                            RenderNoRollCell(c, GetVoidedRowHeight(take));
                        }
                        else
                        {
                            RenderCrossStitchCell(c, GetVoidedRowHeight(take));
                        }
                    });
                    layers.Layer().AlignTop().AlignCenter().PaddingTop(1)
                        .Text(FormatText(rollNumber)).Bold().Underline().FontSize(7f);
                });
            }
            else if (isNoRoll)
            {
                RenderNoRollCell(cell, GetVoidedRowHeight(take));
            }
            else
            {
                RenderCrossStitchCell(cell, GetVoidedRowHeight(take));
            }
            return;
        }

        if (isNoRoll)
        {
            if (isRollChangeMarked && !string.IsNullOrWhiteSpace(rollNumber))
            {
                cell.Layers(layers =>
                {
                    layers.PrimaryLayer().Element(c => RenderNoRollCell(c, 40f));
                    layers.Layer().AlignTop().AlignCenter().PaddingTop(1).Text(FormatText(rollNumber)).Bold().Underline().FontSize(8f);
                });
            }
            else
            {
                RenderNoRollCell(cell, 40f);
            }
            return;
        }

        if (isRollChangeMarked && !string.IsNullOrWhiteSpace(rollNumber))
        {
            cell.Layers(layers =>
            {
                layers.PrimaryLayer().PaddingTop(12).AlignCenter().AlignMiddle().Column(col =>
                {
                    if (showRoll && !string.IsNullOrWhiteSpace(rollVal))
                    {
                        col.Item().AlignCenter().Text(FormatText(rollVal)).FontSize(8.5f);
                    }
                    else if (!showRoll)
                    {
                        col.Item().AlignCenter().Text("—″—").FontSize(8.5f);
                    }
                });

                layers.Layer().AlignTop().AlignCenter().PaddingTop(1).Text(FormatText(rollNumber)).Bold().Underline().FontSize(8f);
            });
        }
        else
        {
            cell.AlignCenter().AlignMiddle().Column(col =>
            {
                if (showRoll && !string.IsNullOrWhiteSpace(rollVal))
                {
                    col.Item().AlignCenter().Text(FormatText(rollVal)).FontSize(8.5f);
                }
                else if (!showRoll)
                {
                    col.Item().AlignCenter().Text("—″—").FontSize(8.5f);
                }
            });
        }
    }

    private void RenderSoundCell(IContainer cell, TakeViewModel take)
    {
        if (take.HasVoidedCameras)
        {
            RenderCrossStitchCell(cell, GetVoidedRowHeight(take));
            return;
        }

        if (take.IsSoundNoRoll)
        {
            RenderNoRollCell(cell, 40f);
            return;
        }

        cell.AlignCenter().AlignMiddle().Text(FormatText(take.ShowSoundNotes ? (take.SoundNotes ?? "") : "—″—")).FontSize(8.5f);
    }

    private void RenderEpisodeCell(IContainer cell, TakeViewModel take, bool forceRepeat)
    {
        if (take.HasVoidedCameras)
        {
            RenderCrossStitchCell(cell, GetVoidedRowHeight(take));
            return;
        }

        if (take.IsSoundOnlyRow || (!take.ShowEpisode && !forceRepeat)) return;
        cell.AlignCenter().AlignMiddle().Text(FormatText(take.Episode ?? "")).FontSize(10f);
    }

    private void RenderSceneCell(IContainer cell, TakeViewModel take, bool forceRepeat)
    {
        if (take.HasVoidedCameras)
        {
            RenderCrossStitchCell(cell, GetVoidedRowHeight(take));
            return;
        }

        if (take.IsSoundOnlyRow || take.IsWildShot || (!take.ShowScene && !forceRepeat)) return;
        cell.AlignCenter().AlignMiddle().Text(FormatText(take.Scene ?? "")).FontSize(10f);
    }

    private void RenderShotCell(IContainer cell, TakeViewModel take, bool forceRepeat)
    {
        if (take.HasVoidedCameras)
        {
            RenderCrossStitchCell(cell, GetVoidedRowHeight(take));
            return;
        }

        if (take.IsSoundOnlyRow || take.IsWildShot || (!take.ShowShot && !forceRepeat)) return;
        string shotStr = take.Shot > 0 ? take.Shot.ToString() : "";
        cell.AlignCenter().AlignMiddle().Text(shotStr).FontSize(10f);
    }

    private void RenderTakeCell(IContainer cell, TakeViewModel take)
    {
        if (take.HasVoidedCameras)
        {
            RenderCrossStitchCell(cell, GetVoidedRowHeight(take));
            return;
        }

        if (take.IsSoundOnlyRow || take.IsWildShot || take.TakeNumber <= 0) return;

        Action<TextDescriptor> configureText = text =>
        {
            text.Span(take.TakeNumber.ToString());
            if (take.IsPickup)
            {
                text.Span(" PU").Superscript();
            }
        };

        if (take.IsCircled)
        {
            cell.Layers(layers =>
            {
                layers.Layer().AlignCenter().AlignMiddle().Svg(CircledTakeSvg);
                layers.PrimaryLayer().AlignCenter().AlignMiddle().Text(text =>
                {
                    text.DefaultTextStyle(x => x.Bold().FontSize(10f));
                    configureText(text);
                });
            });
        }
        else if (take.IsFailed)
        {
            cell.Layers(layers =>
            {
                layers.Layer().AlignCenter().AlignMiddle().Svg(FailedTakeSvg);
                layers.PrimaryLayer().AlignCenter().AlignMiddle().Text(text =>
                {
                    text.DefaultTextStyle(x => x.FontSize(10f));
                    configureText(text);
                });
            });
        }
        else
        {
            cell.AlignCenter().AlignMiddle().Text(text =>
            {
                text.DefaultTextStyle(x => x.FontSize(10f));
                configureText(text);
            });
        }
    }

    private void RenderNotesCell(IContainer cell, TakeViewModel take)
    {
        if (take.HasVoidedCameras)
        {
            RenderCrossStitchCell(cell, GetVoidedRowHeight(take));
            return;
        }

        cell.Row(row =>
        {
            row.RelativeItem().PaddingLeft(4).PaddingRight(take.IsBlooper ? 0 : 4).AlignMiddle().Row(innerRow =>
            {
                if (take.FalseStartCount > 0 || take.IsLongStart)
                {
                    innerRow.AutoItem().AlignMiddle().PaddingRight(5).Row(badgeRow =>
                    {
                        if (take.FalseStartCount > 0)
                        {
                            string fsText = take.FalseStartCount == 1 ? "FS" : $"FS x{take.FalseStartCount}";
                            badgeRow.AutoItem().AlignMiddle().PaddingRight(3)
                                    .Border(0.8f).BorderColor(Colors.Black)
                                    .PaddingHorizontal(3).PaddingVertical(1)
                                    .Text(fsText).FontSize(7.5f).Bold();
                        }
                        if (take.IsLongStart)
                        {
                            badgeRow.AutoItem().AlignMiddle()
                                    .Border(0.8f).BorderColor(Colors.Black)
                                    .PaddingHorizontal(3).PaddingVertical(1)
                                    .Text("LS").FontSize(7.5f).Bold();
                        }
                    });
                }

                innerRow.RelativeItem().AlignMiddle().Element(c => RenderNotesText(c, take.TakeNotes, 8.5f));

                if (take.IsEndBoard || take.IsNoBoard)
                {
                    innerRow.AutoItem().AlignRight().AlignMiddle().PaddingLeft(6).Text(t =>
                    {
                        t.AlignCenter();
                        t.DefaultTextStyle(x => x.FontSize(7.5f).Italic().Bold());
                        if (take.IsEndBoard) t.Span("ΚΛΑΚΕΤΑ\nΤΕΛΟΥΣ");
                        else if (take.IsNoBoard) t.Span("ΧΩΡΙΣ\nΚΛΑΚΕΤΑ");
                    });
                }
            });

            if (take.IsBlooper)
            {
                row.AutoItem().AlignRight().AlignMiddle().PaddingLeft(6)
                   .Border(0.8f).BorderColor(Colors.Black)
                   .PaddingVertical(3).PaddingHorizontal(1)
                   .RotateLeft()
                   .Text("BLOOPER").FontSize(7f).Bold().LetterSpacing(0.08f);
            }
        });
    }
}