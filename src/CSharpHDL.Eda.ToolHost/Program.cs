using CSharpHDL.Eda.ToolHost;

if (args.Length > 0 && args[0].StartsWith("solver-coupling-", StringComparison.Ordinal))
    return await SolverCouplingMain.RunAsync(args);
if (args.Length > 0 && args[0].StartsWith("sampled-experiment-", StringComparison.Ordinal))
    return SampledExperimentMain.Run(args);
if (args.Length > 0 && args[0] == "sampled-converter-stream")
    return SampledConverterMain.RunStream(args);
if (args.Length > 0 && args[0] is "sampled-converter" or "sampled-adc-compare" or "sampled-pwm-rc")
    return SampledConverterMain.Run(args);
if (args.Length > 0 && args[0].StartsWith("fpga-resource-", StringComparison.Ordinal))
    return await FpgaResourceMain.RunAsync(args);
if (args.Length > 0 && args[0].StartsWith("vivado-calibration-", StringComparison.Ordinal))
    return await VivadoCalibrationMain.RunAsync(args);
if (args.Length > 0 && (args[0].StartsWith("vivado-reference-", StringComparison.Ordinal) ||
    args[0].StartsWith("vivado-arty-smoke-", StringComparison.Ordinal)))
    return await VivadoReferenceMain.RunAsync(args);
return await Ecp5ToolHostMain.RunAsync(args);
