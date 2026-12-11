using System;
using UnityEngine;
using UnityEngine.InputSystem;
using TMPro;

namespace GameAI.UI
{
    public class DialogueBoxUI : MonoBehaviour
    {
        [Header("UI References")]
        [SerializeField] private TMP_Text speakerNameText;
        [SerializeField] private TMP_Text dialogueText;

        [Header("Typewriter & Audio Settings")]
        [SerializeField] private float baseCharsPerSecond = 35f;
        [SerializeField] private float quickTapMaxDuration = 0.2f;
        [SerializeField] private AudioSource blipAudioSource;
        [SerializeField] private AudioClip blipClip;
        [SerializeField] private Vector2 pitchRange = new Vector2(0.92f, 1.08f);

        public float SpeedMultiplier { get; private set; } = 1f;
        public bool IsTyping { get; private set; }

        public event Action OnTypingCompleted;

        private float _charTimer;
        private int _totalVisibleChars;
        private int _currentVisibleChars;
        private int _nonSpaceCharsRevealed;
        private bool _pressStartedDuringTyping;
        private float _holdDuration;

        private void Update()
        {
            UpdateInputAndSpeed();

            if (!IsTyping) return;

            _charTimer += Time.unscaledDeltaTime * baseCharsPerSecond * SpeedMultiplier;
            int targetChars = Mathf.FloorToInt(_charTimer);

            if (targetChars > _currentVisibleChars)
            {
                int prevChars = _currentVisibleChars;
                _currentVisibleChars = Mathf.Min(targetChars, _totalVisibleChars);

                if (dialogueText != null)
                {
                    dialogueText.maxVisibleCharacters = _currentVisibleChars;
                }

                PlayBlipForNewlyRevealedChars(prevChars, _currentVisibleChars);

                if (_currentVisibleChars >= _totalVisibleChars)
                {
                    IsTyping = false;
                    _pressStartedDuringTyping = false;
                    OnTypingCompleted?.Invoke();
                }
            }
        }

        private void UpdateInputAndSpeed()
        {
            bool pointerJustPressed = (Mouse.current != null && Mouse.current.leftButton.wasPressedThisFrame) ||
                                      HasAnyTouchStartedThisFrame();

            bool isHolding = IsFastForwardHeld();
            SpeedMultiplier = isHolding ? 2f : 1f;

            if (!IsTyping)
            {
                _pressStartedDuringTyping = false;
                _holdDuration = 0f;
                return;
            }

            if (pointerJustPressed)
            {
                _pressStartedDuringTyping = true;
                _holdDuration = 0f;
            }
            else if (_pressStartedDuringTyping)
            {
                if (isHolding)
                {
                    _holdDuration += Time.unscaledDeltaTime;
                }
                else
                {
                    if (_holdDuration <= quickTapMaxDuration)
                    {
                        SkipToFullText();
                    }
                    _pressStartedDuringTyping = false;
                    _holdDuration = 0f;
                }
            }
        }

        private static bool IsFastForwardHeld()
        {
            if (Keyboard.current != null && Keyboard.current.spaceKey.isPressed)
                return true;

            if (Mouse.current != null && Mouse.current.leftButton.isPressed)
                return true;

            if (Touchscreen.current != null)
            {
                var touches = Touchscreen.current.touches;
                for (int i = 0; i < touches.Count; i++)
                {
                    if (touches[i].press.isPressed)
                        return true;
                }
            }

            return false;
        }

        private static bool HasAnyTouchStartedThisFrame()
        {
            if (Touchscreen.current == null) return false;

            var touches = Touchscreen.current.touches;
            for (int i = 0; i < touches.Count; i++)
            {
                if (touches[i].press.wasPressedThisFrame)
                    return true;
            }

            return false;
        }

        private void PlayBlipForNewlyRevealedChars(int prevChars, int currentChars)
        {
            if (dialogueText == null || dialogueText.textInfo == null) return;

            int charInfoLength = dialogueText.textInfo.characterInfo.Length;
            int maxIndex = Mathf.Min(currentChars, dialogueText.textInfo.characterCount, charInfoLength);

            for (int i = prevChars; i < maxIndex; i++)
            {
                char c = dialogueText.textInfo.characterInfo[i].character;
                if (!char.IsWhiteSpace(c))
                {
                    _nonSpaceCharsRevealed++;
                    if (_nonSpaceCharsRevealed % 2 == 0)
                    {
                        PlayBlipSound();
                    }
                }
            }
        }

        public void ShowDialogue(string speaker, string text)
        {
            gameObject.SetActive(true);

            if (speakerNameText != null)
            {
                speakerNameText.text = string.IsNullOrWhiteSpace(speaker) ? "..." : speaker;
            }

            if (dialogueText != null)
            {
                dialogueText.text = text ?? string.Empty;
                dialogueText.ForceMeshUpdate();
                _totalVisibleChars = dialogueText.textInfo.characterCount;
                _currentVisibleChars = 0;
                dialogueText.maxVisibleCharacters = 0;
            }
            else
            {
                _totalVisibleChars = 0;
                _currentVisibleChars = 0;
            }

            _charTimer = 0f;
            _nonSpaceCharsRevealed = 0;
            _pressStartedDuringTyping = false;
            _holdDuration = 0f;
            IsTyping = _totalVisibleChars > 0;

            if (!IsTyping)
            {
                OnTypingCompleted?.Invoke();
            }
        }

        public void SkipToFullText()
        {
            if (!IsTyping) return;

            _currentVisibleChars = _totalVisibleChars;
            if (dialogueText != null)
            {
                dialogueText.maxVisibleCharacters = _totalVisibleChars;
            }

            IsTyping = false;
            _pressStartedDuringTyping = false;
            OnTypingCompleted?.Invoke();
        }

        public void HideDialogue()
        {
            IsTyping = false;
            _pressStartedDuringTyping = false;
            gameObject.SetActive(false);
        }

        private void PlayBlipSound()
        {
            if (blipAudioSource == null || blipClip == null) return;

            blipAudioSource.pitch = UnityEngine.Random.Range(pitchRange.x, pitchRange.y);
            blipAudioSource.PlayOneShot(blipClip);
        }
    }
}
