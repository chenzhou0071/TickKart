using UnityEngine;
using UnityEngine.InputSystem;

namespace TickKart.Game
{
    /// <summary>
    /// S1 本地输入采样（键位先写死，S6 再做 rebinding）：
    /// W/↑ 油门，S/↓ 刹车，A/← 左转，D/→ 右转，Space=buttons bit0，Z=buttons bit1。
    /// 量化：steer→int8 = round(steer*127)，throttle/brake→0..255。
    /// Autopilot=true 时忽略键盘：满油门 + 固定左转，用于双端自动验收（绕场画圈）。
    /// 注意：ProjectSettings 仅启用新 Input System（activeInputHandler=1），不能使用旧 UnityEngine.Input。
    /// </summary>
    public sealed class LocalInput
    {
        public bool Autopilot;
        public float AutopilotSteer = 0.45f;

        public sbyte Steer;
        public byte Throttle;
        public byte Brake;
        public byte Buttons;

        public void Poll()
        {
            if (Autopilot)
            {
                Steer = QuantizeSteer(AutopilotSteer);
                Throttle = 255;
                Brake = 0;
                Buttons = 0;
                return;
            }

            float steer = 0f;
            float throttle = 0f;
            float brake = 0f;
            byte buttons = 0;
            Keyboard kb = Keyboard.current;
            if (kb != null)
            {
                if (kb.upArrowKey.isPressed || kb.wKey.isPressed) throttle = 1f;
                if (kb.downArrowKey.isPressed || kb.sKey.isPressed) brake = 1f;
                if (kb.leftArrowKey.isPressed || kb.aKey.isPressed) steer -= 1f;
                if (kb.rightArrowKey.isPressed || kb.dKey.isPressed) steer += 1f;
                if (kb.spaceKey.isPressed) buttons |= 1;
                if (kb.zKey.isPressed) buttons |= 2;
            }
            Steer = QuantizeSteer(steer);
            Throttle = (byte)Mathf.Clamp(Mathf.RoundToInt(throttle * 255f), 0, 255);
            Brake = (byte)Mathf.Clamp(Mathf.RoundToInt(brake * 255f), 0, 255);
            Buttons = buttons;
        }

        public static sbyte QuantizeSteer(float v)
        {
            int q = Mathf.RoundToInt(Mathf.Clamp(v, -1f, 1f) * 127f);
            return (sbyte)Mathf.Clamp(q, -127, 127);
        }

        public void Reset()
        {
            Steer = 0;
            Throttle = 0;
            Brake = 0;
            Buttons = 0;
        }
    }
}
