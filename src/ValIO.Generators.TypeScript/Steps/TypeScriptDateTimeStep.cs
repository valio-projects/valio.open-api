using ValIO.Core.Interfaces;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Renderers;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Validation;
using ValIO.Generators.TypeScript.Zod.Ast.Renderers;

namespace ValIO.Generators.TypeScript.Steps;

/// <summary>Generates opt-in decoded models alongside the original HTTP contracts and their validators.</summary>
internal sealed class TypeScriptDateTimeStep : ICodeGenerationStep
{
    /// <summary>Resolves model file names before companion imports are bound.</summary>
    private readonly INamingConverter _naming;

    /// <summary>Creates the companion step with the same naming policy as the wire model step.</summary>
    /// <param name="naming">The shared TypeScript naming converter.</param>
    internal TypeScriptDateTimeStep(INamingConverter naming)
    {
        _naming = naming;
    }

    /// <summary>Identifies the optional companion generation stage.</summary>
    /// <value>The stable pipeline step name.</value>
    public string Name => "typescript-date-time";

    /// <summary>Runs after the wire validators are registered and before the SDK barrel.</summary>
    /// <value>The relative order of this step.</value>
    public int Order => 31;

    /// <summary>Checks whether the SDK requests instant, calendar or duration companions.</summary>
    /// <param name="context">The current generation profile.</param>
    /// <returns>True when the selected adapter needs validation and generation.</returns>
    public bool ShouldExecute(GenerationContext context) => context.PluginOptions is TypeScriptGenerationOptions options &&
        (options.DateTimeAdapter != TypeScriptOptionIds.DateTimeAdapter.None ||
         options.CalendarAdapter != TypeScriptOptionIds.CalendarAdapter.None ||
         options.DurationAdapter != TypeScriptOptionIds.DurationAdapter.None);

    /// <summary>Emits the selected adapters and the models that reach their formats.</summary>
    /// <param name="context">The SDK and the configuration of this invocation.</param>
    /// <param name="ct">The cancellation signal for loading and rendering.</param>
    /// <returns>A task completed after all module exports have been registered.</returns>
    /// <exception cref="InvalidOperationException">The adapter profile is invalid or its symbols cannot be bound.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled generation.</exception>
    public async Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!ShouldExecute(context) || context.PluginOptions is not TypeScriptGenerationOptions options)
            return;
        var errors = new TypeScriptOptionsDescriptor().ValidateOptions(options);
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join("; ", errors));
        if (!context.Configuration.GenerateModels && context.IrDocument.Models.Count > 0)
            throw new InvalidOperationException("Time adapters require generated wire models.");

        var modules = new DateTimeModuleBuilder(context, _naming, options);
        await EmitRuntime(context, options, ct);
        var renderer = new TypeScriptAstRenderer([new ZodNodeRenderer()]);
        foreach (var model in context.DocumentContext.ModelsInDependencyOrder)
        {
            ct.ThrowIfCancellationRequested();
            if (modules.HasCompanion(model))
                TypeScriptModuleFiles.Emit(context, modules.Module(model) + ".ts", modules.Build(model), renderer.Render);
        }
    }

    /// <summary>Emits the shared wire validator and only the runtime modules for enabled adapters.</summary>
    /// <param name="context">The current SDK output.</param>
    /// <param name="options">The validated time adapter selections.</param>
    /// <param name="ct">The generation cancellation signal.</param>
    /// <returns>A task completed once the selected embedded modules are registered.</returns>
    /// <exception cref="InvalidOperationException">A required embedded runtime is missing.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled generation.</exception>
    private static async Task EmitRuntime(GenerationContext context, TypeScriptGenerationOptions options, CancellationToken ct)
    {
        TypeScriptModuleFiles.EmitSource(context, "runtime/wire-codec.ts",
            await ZodSchemasStep.ReadRuntimeAsync("wire-codec.ts", ct), []);
        if (options.UsesDateTimeAdapter || options.UsesCalendarAdapter)
            ValidationRuntimeModule.WireTime.Emit(context);
        if (options.UsesCalendarAdapter)
            TypeScriptModuleFiles.EmitSource(context, "runtime/calendar-adapter.ts",
                await ZodSchemasStep.ReadRuntimeAsync("calendar-adapter.ts", ct),
                [new(DateTimeProjection.Date, true), new(DateTimeProjection.Time, true),
                    new(DateTimeProjection.DateCodec, false), new(DateTimeProjection.TimeCodec, false)]);
        if (options.UsesDurationAdapter)
        {
            ValidationRuntimeModule.Constraints.Emit(context);
            TypeScriptModuleFiles.EmitSource(context, "runtime/duration-adapter.ts",
                await ZodSchemasStep.ReadRuntimeAsync("duration-adapter.ts", ct),
                [new(DateTimeProjection.Duration, true), new(DateTimeProjection.DurationCodec, false)]);
        }
        if (!options.UsesDateTimeAdapter)
            return;

        TypeScriptModuleFiles.EmitSource(context, "runtime/date-time.ts",
            await ZodSchemasStep.ReadRuntimeAsync("date-time.ts", ct), []);
        TypeScriptModuleFiles.EmitSource(context, "runtime/date-time-adapter.ts",
            await ZodSchemasStep.ReadRuntimeAsync($"date-time-{options.DateTimeAdapter}.ts", ct),
            [new(DateTimeProjection.Instant, true), new("parseValioDateTime", false),
                new("formatValioDateTime", false), new("isValioInstant", false)]);
        TypeScriptModuleFiles.EmitSource(context, "runtime/date-time-codec.ts",
            await ZodSchemasStep.ReadRuntimeAsync("date-time-codec.ts", ct), [new(DateTimeProjection.InstantCodec, false)]);
    }
}
