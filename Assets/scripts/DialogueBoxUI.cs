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
        [SerializeField] private AudioSource blipAudioSource;
        [SerializeField] private AudioClip blipClip;
        [SerializeField] private Vector2 pitchRange = new Vector2(0.92f, 1.08f);

        public float SpeedMultiplier { get; private set; } = 1f;
        public bool IsTyping { get; private set; }

        public event Action OnTypingCompleted;

        private float _charTimer;
        private int _totalVisibleChars;
        private int _currentVisibleChars;

        private void Update()
        {
            UpdateSpeedMultiplier();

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

                // Звуковой "блип" на каждую 2-ю букву (пропускаем пробелы)
                if (_currentVisibleChars > prevChars && _currentVisibleChars % 2 == 0)
                {
                    PlayBlipSound();
                }

                if (_currentVisibleChars >= _totalVisibleChars)
                {
                    IsTyping = false;
                    OnTypingCompleted?.Invoke();
                }
            }
        }

        private void UpdateSpeedMultiplier()
        {
            bool spaceHeld = Keyboard.current != null && Keyboard.current.spaceKey.isPressed;
            bool mouseHeld = Mouse.current != null && Mouse.current.leftButton.isPressed;

            SpeedMultiplier = (spaceHeld || mouseHeld) ? 2f : 1f;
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

            _charTimer = 0f;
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
            OnTypingCompleted?.Invoke();
        }

        private void PlayBlipSound()
        {
            if (blipAudioSource == null || blipClip == null) return;

            blipAudioSource.pitch = UnityEngine.Random.Range(pitchRange.x, pitchRange.y);
            blipAudioSource.PlayOneShot(blipClip);
        }
    }
}
