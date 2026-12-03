using System.Text;

namespace DesTelemetria.Core;

public static class Informe
{
    public static string Exportar(IReadOnlyList<(Control C, ResultadoEstado R)> filas, string carpeta, bool admin)
    {
        Directory.CreateDirectory(carpeta);
        var f = System.IO.Path.Combine(carpeta, $"auditoria-{DateTime.Now:yyyyMMdd-HHmmss}.md");
        static string E(Estado e) => e == Estado.NA ? "N/A" : e.ToString();
        static string Esc(string s) => s.Replace("|", "/");

        var sb = new StringBuilder();
        sb.AppendLine("# Auditoría de telemetría y privacidad").AppendLine();
        sb.AppendLine($"- Fecha: {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"- Sistema: {Environment.OSVersion.VersionString}");
        sb.AppendLine($"- Generado por: app des-telemetria (administrador: {(admin ? "Sí" : "No")})").AppendLine();
        sb.AppendLine("## Resumen").AppendLine().AppendLine("| Estado | Cantidad |").AppendLine("|---|---|");
        foreach (var g in filas.GroupBy(x => E(x.R.Estado)).OrderBy(g => g.Key)) sb.AppendLine($"| {g.Key} | {g.Count()} |");
        sb.AppendLine();

        foreach (var cat in filas.GroupBy(x => x.C.Categoria))
        {
            sb.AppendLine($"## {cat.Key}").AppendLine();
            sb.AppendLine("| Id | Sev. | Estado | Hallazgo | Actual | Esperado | Nivel | Admin |").AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var (c, r) in cat)
                sb.AppendLine($"| {c.Id} | {c.Severidad} | **{E(r.Estado)}** | {Esc(c.Titulo)} | {Esc(r.Actual)} | {Esc(r.Esperado)} | {c.Nivel} | {(c.RequiereAdmin ? "Sí" : "No")} |");
            sb.AppendLine();
            var pend = cat.Where(x => x.R.Estado is Estado.EXPUESTO or Estado.REVISAR or Estado.ERROR).ToList();
            if (pend.Count == 0) continue;
            sb.AppendLine("### Qué hacer").AppendLine();
            foreach (var (c, _) in pend)
            {
                sb.AppendLine($"- **{c.Id} · {c.Titulo}**  ");
                sb.AppendLine($"  Por qué: {c.Porque}  ");
                if (c.Tipo != "Manual") sb.AppendLine($"  Acción: `{Motor.AccionTexto(c)}`  ");
                if (!string.IsNullOrEmpty(c.Nota)) sb.AppendLine($"  Nota: {c.Nota}");
            }
            sb.AppendLine();
        }
        File.WriteAllText(f, System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"S-1-5-21-[\d-]+", "S-1-5-21-…"), new UTF8Encoding(true));
        return f;
    }
}
