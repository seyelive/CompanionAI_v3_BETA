using System;
using System.Collections.Generic;
using System.Linq;
using Kingmaker.EntitySystem.Entities;
using CompanionAI_v3.Analysis;
using CompanionAI_v3.GameInterface;

namespace CompanionAI_v3.Core
{
    /// <summary>
    /// ★ v3.2.10: 팀 전술 정보 공유 시스템 (Blackboard 패턴)
    ///
    /// 각 유닛의 상황과 계획을 공유하여 조율된 팀 전술을 가능하게 함.
    /// - 타겟 공유: DPS들이 같은 적 집중 공격
    /// - 전술 신호: 팀 HP에 따라 Attack/Defend/Retreat 전환
    /// - 역할 조율: Tank 도발 시 DPS가 후방 공격
    /// </summary>
    public class TeamBlackboard
    {
        #region Singleton

        private static TeamBlackboard _instance;
        public static TeamBlackboard Instance => _instance ??= new TeamBlackboard();

        private TeamBlackboard() { }

        #endregion

        #region Fields

        /// <summary>유닛별 상황 캐시 (UniqueId → Situation)</summary>
        private readonly Dictionary<string, Situation> _unitSituations = new Dictionary<string, Situation>();

        /// <summary>유닛별 계획 캐시 (UniqueId → TurnPlan)</summary>
        private readonly Dictionary<string, TurnPlan> _unitPlans = new Dictionary<string, TurnPlan>();

        /// <summary>현재 라운드 (캐시 무효화용)</summary>
        private int _currentRound = -1;

        #endregion

        #region Team Tactical State

        /// <summary>팀 공유 타겟 (가장 많이 지정된 적)</summary>
        public BaseUnitEntity SharedTarget { get; private set; }

        /// <summary>팀 평균 HP (%)</summary>
        public float AverageAllyHP { get; private set; }

        /// <summary>위험 상태 아군 수 (HP < 50%)</summary>
        public int LowHPAlliesCount { get; private set; }

        /// <summary>치명적 상태 아군 수 (HP < 30%)</summary>
        public int CriticalHPAlliesCount { get; private set; }

        /// <summary>현재 팀 전술 신호</summary>
        public TacticalSignal CurrentTactic { get; private set; } = TacticalSignal.Attack;

        /// <summary>★ v3.2.20: 팀 신뢰도 (0.0=절망 ~ 1.0=압도)</summary>
        public float TeamConfidence { get; private set; } = 0.5f;

        /// <summary>전투 활성화 여부</summary>
        public bool IsCombatActive { get; private set; }

        #endregion

        #region Combat Lifecycle

        /// <summary>
        /// 전투 시작 시 호출 - Blackboard 초기화
        /// </summary>
        public void InitializeCombat()
        {
            Clear();
            IsCombatActive = true;
            _currentRound = 1;
            Main.Log("[TeamBlackboard] Combat initialized");
        }

        /// <summary>
        /// 전투 종료 시 호출 - 모든 데이터 정리
        /// </summary>
        public void Clear()
        {
            _unitSituations.Clear();
            _unitPlans.Clear();
            SharedTarget = null;
            AverageAllyHP = 100f;
            LowHPAlliesCount = 0;
            CriticalHPAlliesCount = 0;
            CurrentTactic = TacticalSignal.Attack;
            TeamConfidence = 0.5f;
            IsCombatActive = false;
            _currentRound = -1;
            Main.LogDebug("[TeamBlackboard] Cleared");
        }

        #endregion

        #region Registration Methods

        /// <summary>
        /// 유닛의 상황 분석 결과 등록
        /// </summary>
        public void RegisterUnitSituation(string unitId, Situation situation)
        {
            if (string.IsNullOrEmpty(unitId) || situation == null) return;

            _unitSituations[unitId] = situation;
            Main.LogDebug($"[TeamBlackboard] Registered situation for {situation.Unit?.CharacterName}");
        }

        /// <summary>
        /// 유닛의 턴 계획 등록 + 팀 상태 업데이트
        /// </summary>
        public void RegisterUnitPlan(string unitId, TurnPlan plan)
        {
            if (string.IsNullOrEmpty(unitId) || plan == null) return;

            _unitPlans[unitId] = plan;

            // 계획 등록 시마다 팀 상태 재계산
            UpdateTeamAssessment();

            Main.LogDebug($"[TeamBlackboard] Registered plan for {unitId}, Tactic={CurrentTactic}");
        }

        #endregion

        #region Team Assessment

        /// <summary>
        /// 팀 전체 상태 평가 및 전술 신호 결정
        /// </summary>
        public void UpdateTeamAssessment()
        {
            if (_unitSituations.Count == 0) return;

            // 1. 팀 HP 계산
            CalculateTeamHP();

            // 2. 공유 타겟 결정
            DetermineSharedTarget();

            // 3. 전술 신호 결정
            DetermineTacticalSignal();

            // 4. ★ v3.2.20: 팀 신뢰도 계산
            CalculateConfidence();

            Main.LogDebug($"[TeamBlackboard] Team: AvgHP={AverageAllyHP:F0}%, " +
                $"LowHP={LowHPAlliesCount}, Critical={CriticalHPAlliesCount}, " +
                $"Tactic={CurrentTactic}, Confidence={TeamConfidence:F2}, Target={SharedTarget?.CharacterName ?? "None"}");
        }

        private void CalculateTeamHP()
        {
            float totalHP = 0f;
            int allyCount = 0;
            int lowHPCount = 0;
            int criticalCount = 0;

            foreach (var kvp in _unitSituations)
            {
                var situation = kvp.Value;
                if (situation?.Unit == null) continue;

                float hp = situation.HPPercent;
                totalHP += hp;
                allyCount++;

                if (hp < 50f) lowHPCount++;
                if (hp < 30f) criticalCount++;
            }

            AverageAllyHP = allyCount > 0 ? totalHP / allyCount : 100f;
            LowHPAlliesCount = lowHPCount;
            CriticalHPAlliesCount = criticalCount;
        }

        private void DetermineSharedTarget()
        {
            // 각 유닛의 BestTarget을 집계하여 가장 많이 지정된 적 선택
            var targetCounts = new Dictionary<BaseUnitEntity, int>();

            foreach (var kvp in _unitSituations)
            {
                var target = kvp.Value?.BestTarget;
                if (target == null || target.LifeState.IsDead) continue;

                if (!targetCounts.ContainsKey(target))
                    targetCounts[target] = 0;
                targetCounts[target]++;
            }

            if (targetCounts.Count == 0)
            {
                SharedTarget = null;
                return;
            }

            // 가장 많이 선택된 타겟 (동률 시 HP 낮은 적 우선)
            SharedTarget = targetCounts
                .OrderByDescending(kvp => kvp.Value)
                .ThenBy(kvp => CombatAPI.GetHPPercent(kvp.Key))
                .First().Key;
        }

        private void DetermineTacticalSignal()
        {
            // 전술 결정 로직:
            // - Attack: 팀이 건강하고 위험 아군이 적음
            // - Defend: 일부 아군이 위험하지만 전투 가능
            // - Retreat: 팀이 위험 상태

            if (AverageAllyHP >= 60f && LowHPAlliesCount <= 1)
            {
                CurrentTactic = TacticalSignal.Attack;
            }
            else if (AverageAllyHP >= 40f && CriticalHPAlliesCount <= 1)
            {
                CurrentTactic = TacticalSignal.Defend;
            }
            else
            {
                CurrentTactic = TacticalSignal.Retreat;
            }
        }

        /// <summary>
        /// ★ v3.2.20: 팀 신뢰도 계산
        /// Confidence = AllyHP(40%) + EnemyDamage(35%) + NumberAdvantage(25%)
        /// </summary>
        private void CalculateConfidence()
        {
            if (_unitSituations.Count == 0)
            {
                TeamConfidence = 0.5f;
                return;
            }

            // 1. 아군 HP 비율 (0-1)
            float allyHPFactor = AverageAllyHP / 100f;

            // 2. 적 피해 비율 (0-1) - 적 HP가 낮을수록 높음
            float avgEnemyHP = GetAverageEnemyHP();
            float enemyDamageFactor = (100f - avgEnemyHP) / 100f;

            // 3. 수적 우위 (0-1)
            int allyCount = _unitSituations.Count;
            int enemyCount = GetTotalEnemyCount();
            float numberFactor = Math.Min(1f, Math.Max(0f, (float)allyCount / (enemyCount + 0.1f) * 0.5f));

            // 가중치 합산 (40% + 35% + 25% = 100%)
            TeamConfidence = Math.Min(1f, Math.Max(0f,
                allyHPFactor * 0.4f +
                enemyDamageFactor * 0.35f +
                numberFactor * 0.25f
            ));

            Main.LogDebug($"[TeamBlackboard] Confidence={TeamConfidence:F2} " +
                $"(AllyHP={allyHPFactor:F2}, EnemyDmg={enemyDamageFactor:F2}, Numbers={numberFactor:F2})");
        }

        private float GetAverageEnemyHP()
        {
            var enemies = _unitSituations.Values
                .Where(s => s?.Enemies != null)
                .SelectMany(s => s.Enemies)
                .Where(e => e != null && !e.LifeState.IsDead)
                .Distinct()
                .ToList();

            if (enemies.Count == 0) return 50f;
            return enemies.Average(e => CombatAPI.GetHPPercent(e));
        }

        private int GetTotalEnemyCount()
        {
            return _unitSituations.Values
                .Where(s => s?.Enemies != null)
                .SelectMany(s => s.Enemies)
                .Where(e => e != null && !e.LifeState.IsDead)
                .Distinct()
                .Count();
        }

        #endregion

        #region Query Methods

        /// <summary>
        /// 특정 유닛의 캐시된 상황 조회
        /// </summary>
        public Situation GetUnitSituation(string unitId)
        {
            return _unitSituations.TryGetValue(unitId, out var situation) ? situation : null;
        }

        /// <summary>
        /// 특정 유닛의 캐시된 계획 조회
        /// </summary>
        public TurnPlan GetUnitPlan(string unitId)
        {
            return _unitPlans.TryGetValue(unitId, out var plan) ? plan : null;
        }

        /// <summary>
        /// 팀에 힐러가 있는지 확인
        /// </summary>
        public bool HasActiveHealer()
        {
            foreach (var kvp in _unitSituations)
            {
                var situation = kvp.Value;
                if (situation?.AvailableHeals?.Count > 0 && situation.HPPercent > 30f)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 가장 위험한 아군 조회 (힐 우선순위)
        /// </summary>
        public BaseUnitEntity GetMostWoundedAlly()
        {
            BaseUnitEntity mostWounded = null;
            float lowestHP = float.MaxValue;

            foreach (var kvp in _unitSituations)
            {
                var situation = kvp.Value;
                if (situation?.Unit == null) continue;

                if (situation.HPPercent < lowestHP)
                {
                    lowestHP = situation.HPPercent;
                    mostWounded = situation.Unit;
                }
            }

            return mostWounded;
        }

        /// <summary>
        /// 특정 적을 타겟으로 지정한 아군 수
        /// </summary>
        public int CountAlliesTargeting(BaseUnitEntity enemy)
        {
            if (enemy == null) return 0;

            int count = 0;
            foreach (var kvp in _unitSituations)
            {
                if (kvp.Value?.BestTarget == enemy)
                    count++;
            }
            return count;
        }

        /// <summary>
        /// 팀 공유 타겟 강제 설정 (Tank 도발 등)
        /// </summary>
        public void SetSharedTarget(BaseUnitEntity target)
        {
            if (target == null || target.LifeState.IsDead) return;
            SharedTarget = target;
            Main.Log($"[TeamBlackboard] Shared target set: {target.CharacterName}");
        }

        #endregion

        #region Debug

        public override string ToString()
        {
            return $"[TeamBlackboard] Units={_unitSituations.Count}, " +
                   $"AvgHP={AverageAllyHP:F0}%, Tactic={CurrentTactic}, " +
                   $"Target={SharedTarget?.CharacterName ?? "None"}";
        }

        #endregion
    }

    /// <summary>
    /// 팀 전술 신호
    /// </summary>
    public enum TacticalSignal
    {
        /// <summary>공격적 - 버프 스킵, 즉시 공격</summary>
        Attack,

        /// <summary>방어적 - 힐/버프 우선, 신중한 공격</summary>
        Defend,

        /// <summary>철수 - 힐/후퇴 우선, 생존 최우선</summary>
        Retreat
    }
}
