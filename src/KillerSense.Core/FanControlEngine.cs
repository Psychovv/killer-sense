namespace KillerSense.Core;

/// <summary>Estado geral do controle (mostrado na interface e no log).</summary>
public enum EngineState
{
    /// <summary>Todas as fans no Auto do EC (repouso ou curva ainda não assumiu).</summary>
    Auto,

    /// <summary>Ao menos uma fan sendo controlada pela curva.</summary>
    Curve,

    /// <summary>Temperatura de emergência: fans no Max até esfriar.</summary>
    Emergency,

    /// <summary>Sensor de temperatura em falha: fans no Auto, curva suspensa.</summary>
    SensorFault,

    /// <summary>Outro programa (ex.: PredatorSense) mudou o modo das fans: o controle pausou.</summary>
    ExternalOverride,

    /// <summary>Erro ao gravar no firmware: Auto restaurado e controle pausado.</summary>
    FirmwareFault,

    /// <summary>Pausado pelo sistema (suspensão) ou pelo usuário.</summary>
    Paused,

    /// <summary>Desativado pelo usuário ("Encerrar killer-sense"): Auto do EC, sem chamadas ao firmware, até reativar.</summary>
    Disabled,
}

/// <summary>Perfil de fans usado pelo motor (o perfil completo, com JSON, vem depois).</summary>
public sealed record FanProfile(FanCurve CpuCurve, FanCurve GpuCurve, FanTuning Tuning, double CpuEntryTemperature, double GpuEntryTemperature)
{
    /// <summary>
    /// Perfil padrão do killer-sense (silencioso em repouso, assume a partir de 60/55 °C).
    /// Curva em "S": sobe devagar perto da entrada e acelera perto da emergência (95/87 °C), para não
    /// ficar barulhento à toa e ainda assim sobrar fôlego antes do Max de emergência (i7/i9-14700/14900HX
    /// + RTX 4070 Laptop: TjMax de 100 °C na CPU, limite térmico de 87 °C na GPU medido no A18).
    /// </summary>
    public static FanProfile Default { get; } = new(
        FanCurve.Create([new(60, 0), new(66, 10), new(72, 20), new(78, 35), new(84, 55), new(89, 75), new(93, 90), new(95, 100)]),
        FanCurve.Create([new(55, 0), new(60, 10), new(65, 20), new(70, 32), new(75, 48), new(80, 65), new(84, 82), new(87, 100)]),
        new FanTuning(),
        SafetyPolicy.DefaultCpuEntryTemperature,
        SafetyPolicy.DefaultGpuEntryTemperature);
}

/// <summary>Resultado de um ciclo.</summary>
public sealed record EngineSnapshot(
    EngineState State,
    double? CpuTemperature,
    double? GpuTemperature,
    OperatingMode? OperatingMode,
    FanDecision Cpu,
    FanDecision Gpu,
    string? Message,
    int? CpuFanRpm = null,
    int? GpuFanRpm = null)
{
    /// <summary>Verdadeiro se alguma fan não está no Auto do EC por decisão do serviço (vale para o watchdog).</summary>
    public bool ManualActive => Cpu.Mode != FanMode.Auto || Gpu.Mode != FanMode.Auto;
}

/// <summary>
/// Um ciclo do controle de fans sobre um <see cref="IAcerFirmware"/>. Sem threads, sem relógio próprio:
/// o serviço chama <see cref="Tick"/> a cada segundo. Toda decisão de segurança está aqui para ser testável.
/// </summary>
public sealed class FanControlEngine
{
    private readonly IAcerFirmware _fw;
    private HybridFanController _cpuCtl;
    private HybridFanController _gpuCtl;
    private readonly SensorFilter _cpuTemp = SensorFilter.ForTemperature();
    private readonly EmergencyMonitor _emergency = new();
    private readonly Dictionary<Fan, FanMode> _applied = new() { [Fan.Cpu] = FanMode.Auto, [Fan.Gpu] = FanMode.Auto };
    private readonly Dictionary<Fan, int?> _appliedPercent = new() { [Fan.Cpu] = null, [Fan.Gpu] = null };
    private OperatingMode? _lastMode;
    private double? _lastGpuTemperature;
    private int? _cpuRpm;
    private int? _gpuRpm;
    private readonly Queue<double> _overrideTimes = new();
    private bool _paused;
    private bool _pausedReadsMode;   // pausado, mas ainda lê o modo (leitura simples, sem SMI) para a tela não ficar velha
    private EngineState? _pauseReason;
    private string? _pauseMessage;
    private double _clock;           // segundos acumulados pelos Ticks (não depende do relógio do sistema)
    private double _overrideAt;      // _clock da última mudança externa
    private bool _overrideLocked;    // mudanças externas demais: só retoma manualmente ou ao reiniciar

    public FanControlEngine(IAcerFirmware firmware, FanProfile profile)
    {
        ArgumentNullException.ThrowIfNull(firmware);
        ArgumentNullException.ThrowIfNull(profile);
        _fw = firmware;
        Profile = profile;
        _cpuCtl = new HybridFanController(profile.CpuCurve, profile.Tuning, profile.CpuEntryTemperature);
        _gpuCtl = new HybridFanController(profile.GpuCurve, profile.Tuning, profile.GpuEntryTemperature);
    }

    /// <summary>Último resultado.</summary>
    public EngineSnapshot? Last { get; private set; }

    /// <summary>Perfil em uso.</summary>
    public FanProfile Profile { get; private set; }

    /// <summary>
    /// Troca o perfil sem reiniciar. As curvas recomeçam do zero (sem histórico de histerese/rampa);
    /// failsafe, emergência e pausas não mudam. O modo aplicado nas fans é corrigido no próximo ciclo.
    /// </summary>
    public void SetProfile(FanProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var cpu = new HybridFanController(profile.CpuCurve, profile.Tuning, profile.CpuEntryTemperature);
        var gpu = new HybridFanController(profile.GpuCurve, profile.Tuning, profile.GpuEntryTemperature);
        Profile = profile;
        _cpuCtl = cpu;
        _gpuCtl = gpu;
    }

    /// <summary>Coloca as duas fans no Auto do EC e confirma por leitura. Lança se não conseguir.</summary>
    public void RestoreAuto()
    {
        _fw.SetFanModes(new Dictionary<Fan, FanMode> { [Fan.Cpu] = FanMode.Auto, [Fan.Gpu] = FanMode.Auto });
        _applied[Fan.Cpu] = FanMode.Auto;
        _applied[Fan.Gpu] = FanMode.Auto;
        _appliedPercent[Fan.Cpu] = null;
        _appliedPercent[Fan.Gpu] = null;
        _cpuCtl.Reset();
        _gpuCtl.Reset();
        if (_fw.GetFanModes() != (FanMode.Auto, FanMode.Auto))
        {
            throw new FirmwareException("O firmware não confirmou o Auto depois de SetGamingFanBehavior.");
        }
    }

    /// <summary>Pausa o controle já com as fans no Auto.</summary>
    /// <param name="readMode">false = nenhuma chamada ao firmware durante a pausa (ex.: suspensão).</param>
    public void Pause(string reason, bool readMode = true)
    {
        RestoreAuto();
        _paused = true;
        _pausedReadsMode = readMode;
        _pauseReason = EngineState.Paused;
        _pauseMessage = reason;
    }

    /// <summary>Desativa o controle: Auto do EC e nenhuma chamada ao firmware até <see cref="Resume"/>.</summary>
    public void Disable(string reason)
    {
        RestoreAuto();
        _paused = true;
        _pausedReadsMode = false;
        _pauseReason = EngineState.Disabled;
        _pauseMessage = reason;
    }

    /// <summary>
    /// Troca o modo de operação a pedido do usuário e confirma por leitura. Não "segura" o modo: se o
    /// PredatorSense ou a tecla mudarem depois, vale a mudança deles (decisão do usuário, 2026-11-06).
    /// </summary>
    /// <param name="onAc">Fonte de energia atual; null = desconhecida (recusa).</param>
    /// <exception cref="InvalidOperationException">Desativado, energia desconhecida ou modo não permitido.</exception>
    public void SetOperatingMode(OperatingMode mode, bool? onAc)
    {
        if (IsDisabled)
        {
            throw new InvalidOperationException("O killer-sense está desativado; ative-o para trocar o modo.");
        }

        if (onAc is not { } ac)
        {
            throw new InvalidOperationException("Não foi possível saber se o notebook está na tomada; o modo não foi trocado.");
        }

        if (!OperatingModes.IsAllowed(mode, ac))
        {
            throw new InvalidOperationException(ac ? "O modo Eco só existe na bateria." : "Desempenho e Turbo só funcionam na tomada.");
        }

        _fw.SetOperatingMode(mode);
        var read = _fw.GetOperatingMode();
        _lastMode = read;
        if (read != mode)
        {
            throw new FirmwareException($"O firmware não confirmou o modo {mode} (leu {read}).");
        }
    }

    /// <summary>Verdadeiro enquanto desativado pelo usuário.</summary>
    public bool IsDisabled => _paused && _pauseReason == EngineState.Disabled;

    /// <summary>Retoma o controle depois de uma pausa (pedido manual: também libera o bloqueio de mudanças externas).</summary>
    public void Resume()
    {
        _paused = false;
        _pauseReason = null;
        _pauseMessage = null;
        _overrideLocked = false;
        _overrideTimes.Clear();
    }

    /// <param name="elapsedSeconds">Tempo desde o ciclo anterior.</param>
    /// <param name="gpuTemperature">Temperatura válida da GPU (NVML); null = sem leitura ⇒ fan da GPU no Auto do EC.</param>
    public EngineSnapshot Tick(double elapsedSeconds, double? gpuTemperature = null)
    {
        _lastGpuTemperature = gpuTemperature;
        if (double.IsFinite(elapsedSeconds) && elapsedSeconds > 0)
        {
            _clock += Math.Min(elapsedSeconds, 60);
        }

        if (_paused && _pauseReason == EngineState.ExternalOverride && !_overrideLocked
            && _clock - _overrideAt >= SafetyPolicy.ExternalOverrideResumeSeconds)
        {
            // Retomada automática (§7): sempre recomeça do Auto.
            try
            {
                RestoreAuto();
                _paused = false;
                _pauseReason = null;
                _pauseMessage = null;
            }
            catch (FirmwareException ex)
            {
                return FailAndPause(EngineState.FirmwareFault, $"Erro ao retomar: {ex.Message}");
            }
        }

        if (_paused)
        {
            _cpuRpm = _gpuRpm = null; // pausado: sem controle de fans, sem RPM
            if (_pausedReadsMode)
            {
                _lastMode = TryReadMode() ?? _lastMode;
            }

            return Publish(_pauseReason ?? EngineState.Paused, _pauseMessage);
        }

        try
        {
            return TickCore(elapsedSeconds, gpuTemperature);
        }
        catch (FirmwareException ex)
        {
            return FailAndPause(EngineState.FirmwareFault, $"Erro no firmware: {ex.Message}");
        }
    }

    private EngineSnapshot TickCore(double dt, double? gpuTemperature)
    {
        _cpuTemp.Add(TryRead(() => _fw.ReadSensor(Sensor.CpuTemperature)));
        _cpuRpm = (int?)TryRead(() => _fw.ReadSensor(Sensor.CpuFanRpm)); // só telemetria (não decide nada)
        _gpuRpm = (int?)TryRead(() => _fw.ReadSensor(Sensor.GpuFanRpm));
        var mode = TryReadMode() ?? _lastMode;
        _lastMode = mode;
        var floorMode = mode ?? OperatingMode.Turbo; // sem leitura do modo: usa o piso mais alto

        // 1) Sensor em falha → Auto do EC.
        if (_cpuTemp.IsFaulted)
        {
            EnsureAllAuto();
            return Publish(EngineState.SensorFault, $"{SafetyPolicy.MaxConsecutiveInvalidReadings} leituras inválidas seguidas da temperatura da CPU.");
        }

        var temp = _cpuTemp.Value;
        if (temp is not { } t)
        {
            EnsureAllAuto(); // ainda sem leitura válida
            return Publish(EngineState.Auto, null);
        }

        // 2) Emergência → Max (única situação em que o serviço usa Max).
        var wasEmergency = _emergency.IsActive;
        if (_emergency.Update(t, gpuTemperature))
        {
            if (_applied[Fan.Cpu] != FanMode.Max || _applied[Fan.Gpu] != FanMode.Max)
            {
                ApplyModes(new() { [Fan.Cpu] = FanMode.Max, [Fan.Gpu] = FanMode.Max });
                _cpuCtl.Reset();
                _gpuCtl.Reset();
            }

            return Publish(EngineState.Emergency, EmergencyMessage(t, gpuTemperature));
        }

        if (wasEmergency)
        {
            EnsureAllAuto();
            return Publish(EngineState.Auto, "Emergência encerrada; fans de volta ao Auto.");
        }

        // 3) Mudança feita por fora (PredatorSense, tecla, etc.): não brigar. Só com fan em Custom, e uma
        //    leitura só para as duas (cada leitura do modo é um SMI, que pausa todos os núcleos).
        if (_applied[Fan.Cpu] == FanMode.Custom || _applied[Fan.Gpu] == FanMode.Custom)
        {
            var (cpuNow, gpuNow) = _fw.GetFanModes();
            Fan? changed = _applied[Fan.Cpu] == FanMode.Custom && cpuNow != FanMode.Custom ? Fan.Cpu
                : _applied[Fan.Gpu] == FanMode.Custom && gpuNow != FanMode.Custom ? Fan.Gpu
                : null;
            if (changed is { } fan)
            {
                _cpuCtl.Reset();
                _gpuCtl.Reset();
                _applied[Fan.Cpu] = cpuNow;
                _applied[Fan.Gpu] = gpuNow;
                while (_overrideTimes.Count > 0 && _clock - _overrideTimes.Peek() > SafetyPolicy.ExternalOverrideWindowSeconds)
                {
                    _overrideTimes.Dequeue();
                }

                _overrideTimes.Enqueue(_clock);
                _overrideAt = _clock;
                _overrideLocked = _overrideTimes.Count > SafetyPolicy.MaxExternalOverrides;
                _paused = true;
                _pausedReadsMode = true; // a tecla/PredatorSense podem mudar o modo junto
                _pauseReason = EngineState.ExternalOverride;
                _pauseMessage = _overrideLocked
                    ? $"O modo da fan {fan} foi alterado por outro programa {_overrideTimes.Count} vezes em {SafetyPolicy.ExternalOverrideWindowSeconds / 60:0} min; controle pausado até retomar manualmente ou reiniciar o serviço."
                    : $"O modo da fan {fan} foi alterado por outro programa; controle pausado, retomada automática em {SafetyPolicy.ExternalOverrideResumeSeconds:0} s.";
                return Publish(EngineState.ExternalOverride, _pauseMessage);
            }
        }

        // 4) Curva híbrida por fan. Sem leitura da GPU (NVML ainda não integrado, ou dGPU desligada pelo
        //    Optimus), a fan da GPU fica no Auto do EC — que tem a proteção do próprio firmware.
        var cpu = _cpuCtl.Step(t, floorMode, dt);
        var gpu = gpuTemperature is { } g ? _gpuCtl.Step(g, floorMode, dt) : FanDecision.Auto;
        if (gpuTemperature is null)
        {
            _gpuCtl.Reset();
        }
        Apply(Fan.Cpu, cpu, Fan.Gpu, gpu);
        var state = cpu.Mode == FanMode.Custom || gpu.Mode == FanMode.Custom ? EngineState.Curve : EngineState.Auto;
        return Publish(state, null);
    }

    private void Apply(Fan a, FanDecision da, Fan b, FanDecision db)
    {
        // % primeiro (o EC guarda o % mesmo em Auto), depois o modo numa única chamada.
        foreach (var (fan, d) in new[] { (a, da), (b, db) })
        {
            if (d.Mode == FanMode.Custom && d.Percent is { } p && _appliedPercent[fan] != p)
            {
                _fw.SetFanSpeedPercent(fan, p);
                _appliedPercent[fan] = p;
            }
        }

        var changes = new Dictionary<Fan, FanMode>();
        foreach (var (fan, d) in new[] { (a, da), (b, db) })
        {
            if (_applied[fan] != d.Mode)
            {
                changes[fan] = d.Mode;
            }
        }

        if (changes.Count > 0)
        {
            ApplyModes(changes);
        }
    }

    private void ApplyModes(Dictionary<Fan, FanMode> modes)
    {
        _fw.SetFanModes(modes);
        foreach (var (fan, mode) in modes)
        {
            _applied[fan] = mode;
            if (mode != FanMode.Custom)
            {
                _appliedPercent[fan] = null;
            }
        }
    }

    private void EnsureAllAuto()
    {
        if (_applied[Fan.Cpu] != FanMode.Auto || _applied[Fan.Gpu] != FanMode.Auto)
        {
            RestoreAuto();
        }

        _cpuCtl.Reset();
        _gpuCtl.Reset();
    }

    private EngineSnapshot FailAndPause(EngineState state, string message)
    {
        string full = message;
        try
        {
            RestoreAuto();
        }
        catch (FirmwareException ex)
        {
            full += $" | Falha ao restaurar o Auto: {ex.Message}";
        }

        _paused = true;
        _pausedReadsMode = false; // falha: nenhuma chamada ao firmware até retomar
        _pauseReason = state;
        _pauseMessage = full;
        return Publish(state, full);
    }

    /// <summary>Diz qual sensor disparou a emergência; abaixo do limite, quanto falta esfriar para sair.</summary>
    public static string EmergencyMessage(double cpuTemperature, double? gpuTemperature)
    {
        var hot = new List<string>(2);
        if (cpuTemperature >= SafetyPolicy.CpuEmergencyTemperature)
        {
            hot.Add($"CPU {cpuTemperature:0} °C (limite {SafetyPolicy.CpuEmergencyTemperature:0} °C)");
        }

        if (gpuTemperature is { } g && g >= SafetyPolicy.GpuEmergencyTemperature)
        {
            hot.Add($"GPU {g:0} °C (limite {SafetyPolicy.GpuEmergencyTemperature:0} °C)");
        }

        if (hot.Count > 0)
        {
            return $"Temperatura de emergência: {string.Join(" e ", hot)}.";
        }

        var now = gpuTemperature is { } gNow ? $"CPU {cpuTemperature:0} °C, GPU {gNow:0} °C" : $"CPU {cpuTemperature:0} °C";
        return $"Emergência: fans no máximo até a CPU cair a {SafetyPolicy.CpuEmergencyTemperature - SafetyPolicy.EmergencyReleaseMargin:0} °C "
            + $"e a GPU a {SafetyPolicy.GpuEmergencyTemperature - SafetyPolicy.EmergencyReleaseMargin:0} °C (agora {now}).";
    }

    private EngineSnapshot Publish(EngineState state, string? message)
    {
        Last = new EngineSnapshot(
            state,
            _cpuTemp.Value,
            _lastGpuTemperature,
            _lastMode,
            new FanDecision(_applied[Fan.Cpu], _appliedPercent[Fan.Cpu]),
            new FanDecision(_applied[Fan.Gpu], _appliedPercent[Fan.Gpu]),
            message,
            _cpuRpm,
            _gpuRpm);
        return Last;
    }

    private OperatingMode? TryReadMode()
    {
        try
        {
            return _fw.GetOperatingMode();
        }
        catch (FirmwareException)
        {
            return null;
        }
    }

    private static double? TryRead(Func<int> read)
    {
        try
        {
            return read();
        }
        catch (FirmwareException)
        {
            return null;
        }
    }
}
