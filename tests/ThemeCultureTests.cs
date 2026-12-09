using System.Globalization;
using System.Threading;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using SystemReduct.UI;

namespace SystemReduct.Tests
{
    public static class ThemeCultureTests
    {
        private const string Suite = "ThemeCultureTests";

        public static void Register(TestRegistry reg)
        {
            // Comportamento atual valido
            reg.AddBehavior(Suite, "CreateRoundedButtonTemplate_IntegerRadius_SucceedsInPtBR", CreateRoundedButtonTemplate_IntegerRadius_SucceedsInPtBR);
            reg.AddBehavior(Suite, "BrushFromHex_ReturnsFrozenSolidColorBrush", BrushFromHex_ReturnsFrozenSolidColorBrush);
            reg.AddBehavior(Suite, "GaugeAndSparkline_InstantiateSafely", GaugeAndSparkline_InstantiateSafely);

            // Caracterizacao do defeito AUD-QA-03 (cultura pt-BR quebra raio decimal ao aplicar o ControlTemplate)
            reg.AddCharacterization(Suite, "AUD_QA_03_DecimalRadiusInPtBR_CurrentlyThrowsOnApplyTemplate", AUD_QA_03_DecimalRadiusInPtBR_CurrentlyThrowsOnApplyTemplate);

            // Regressao futura para a Etapa 7
            reg.AddPendingRegression(Suite, "AUD_QA_03_DecimalRadiusInPtBR_UsesInvariantCultureAndCachesTemplate", "Pendente Etapa 7 (fix/lifecycle-telemetry-and-ui)");
        }

        private static void CreateRoundedButtonTemplate_IntegerRadius_SucceedsInPtBR()
        {
            CultureInfo prev = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("pt-BR");
                ControlTemplate tpl = Theme.CreateRoundedButtonTemplate(6);
                Assert.NotNull(tpl, "Template com raio inteiro deve ser criado com sucesso.");
                Button btn = new Button();
                btn.Template = tpl;
                Assert.True(btn.ApplyTemplate(), "ApplyTemplate deveria aplicar template com raio inteiro.");
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = prev;
            }
        }

        private static void BrushFromHex_ReturnsFrozenSolidColorBrush()
        {
            SolidColorBrush b = Theme.BrushFromHex("#38BDF8");
            Assert.NotNull(b, "Brush nao deve ser null.");
            Assert.True(b.IsFrozen, "Brush deveria estar frozen para performance em WPF.");
        }

        private static void GaugeAndSparkline_InstantiateSafely()
        {
            GaugeControl gauge = new GaugeControl(80, 7, Theme.AccentCpu, "CPU");
            gauge.SetValue(50, "50%");
            gauge.SetValue(100, "100%");
            gauge.SetValue(-5, "0%");

            SparklineCanvas spark = new SparklineCanvas(Theme.ColorFromHex("#38BDF8"), 50);
            spark.UpdateData(new double[] { 0, 25, 50, 100 });
            Assert.NotNull(gauge, "GaugeControl deve instanciar corretamente.");
            Assert.NotNull(spark, "SparklineCanvas deve instanciar corretamente.");
        }

        private static void AUD_QA_03_DecimalRadiusInPtBR_CurrentlyThrowsOnApplyTemplate()
        {
            CultureInfo prev = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("pt-BR");
                ControlTemplate tpl = Theme.CreateRoundedButtonTemplate(6.5);
                Button btn = new Button();
                btn.Template = tpl;
                // Caracterizacao AUD-QA-03: em pt-BR, 6.5 vira "6,5" no XAML diferido e falha em ApplyTemplate()
                XamlParseException ex = Assert.Throws<XamlParseException>(delegate
                {
                    btn.ApplyTemplate();
                }, "Caracterizacao AUD-QA-03: atualmente raio decimal em pt-BR lanca XamlParseException ao aplicar template.");
                Assert.Contains("6,5", ex.Message, "Mensagem de erro deve confirmar o texto '6,5' gerado pela cultura pt-BR.");
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = prev;
            }
        }
    }
}
