using System;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using TMPro;
using GameAI.Core;

namespace GameAI.UI
{
    public class ChoiceCrosshairUI : MonoBehaviour
    {
        public enum SectorDirection
        {
            None = -1,
            Up = 0,
            Left = 1,
            Down = 2,
            Right = 3
        }

        [Serializable]
        public class SectorSlot
        {
            public Button button;
            [HideInInspector] public Image image;
            [HideInInspector] public TMP_Text label;
            [HideInInspector] public Color toneColor = Color.white;
            [HideInInspector] public bool isHovered;
        }

        [Header("Center Divider")]
        [SerializeField] private Image centerCross;
        [SerializeField] private Color idleCrossColor = Color.white;

        [Header("4 Sectors (Drag Buttons Only)")]
        [SerializeField] private SectorSlot upSector;
        [SerializeField] private SectorSlot leftSector;
        [SerializeField] private SectorSlot downSector;
        [SerializeField] private SectorSlot rightSector;

        [Header("Custom Input & Fly Animation")]
        [SerializeField] private RectTransform downTextTransform;
        [SerializeField] private TMP_InputField customPlanInput;
        [SerializeField] private float inputFlySpeed = 16f;

        [Header("Architecture Flags")]
        [SerializeField] private bool isAuthorLogActive = false;
        [SerializeField] private bool requireRealityCheck = true;

        [Header("Colors & Animation")]
        [SerializeField] private Color idleSectorColor = new Color(0f, 0f, 0f, 0.78f);
        [SerializeField] private Color aggressiveColor = new Color(0.95f, 0.22f, 0.22f, 1f);
        [SerializeField] private Color kindColor = new Color(0.22f, 0.88f, 0.38f, 1f);
        [SerializeField] private Color neutralColor = new Color(0.75f, 0.92f, 1f, 1f);
        [SerializeField] private Color customInputColor = Color.white;
        [SerializeField] private Color authorEchoColor = new Color(1f, 0.84f, 0.25f, 1f);
        [SerializeField] private float hoverScale = 1.05f;
        [SerializeField] private float transitionSpeed = 12f;
        [SerializeField] private float stickDeadzone = 0.5f;

        public event Action OnAuthorEchoTriggered;
        public event Action<ChoiceOption> OnLeftChoiceSelected;
        public event Action<ChoiceOption> OnRightChoiceSelected;
        public event Action<string> OnCustomPlanSubmitted;
        public event Action<string> OnCustomPlanBypassedToStory;

        private ChoiceOption _currentLeftOption;
        private ChoiceOption _currentRightOption;
        private SectorSlot[] _allSectors;

        private SectorDirection _focusedDirection = SectorDirection.None;
        private bool _stickWasTilted;

        // Состояние полёта нижнего текста без корутин
        private bool _isFlyingText;
        private Vector3 _downTextStartPos;
        private Vector3 _downTextStartScale;

        private void Awake()
        {
            _allSectors = new[] { upSector, leftSector, downSector, rightSector };

            upSector.toneColor = authorEchoColor;
            downSector.toneColor = customInputColor;
            leftSector.toneColor = neutralColor;
            rightSector.toneColor = neutralColor;

            if (centerCross != null) centerCross.color = idleCrossColor;

            for (int i = 0; i < _allSectors.Length; i++)
            {
                SectorSlot s = _allSectors[i];
                if (s == null || s.button == null) continue;

                s.image = s.button.GetComponent<Image>();
                s.label = s.button.GetComponentInChildren<TMP_Text>(true);

                if (s.image != null)
                {
                    s.image.color = idleSectorColor;
                    if (s.image.sprite != null && s.image.sprite.texture != null && s.image.sprite.texture.isReadable)
                    {
                        s.image.alphaHitTestMinimumThreshold = 0.1f;
                    }
                }

                // Лёгкий хендлер наведения без EventTrigger
                var hoverHandler = s.button.gameObject.AddComponent<SectorHoverRelay>();
                SectorDirection dir = (SectorDirection)i;
                hoverHandler.Init(
                    () => { if (IsDirectionAvailable(dir)) { s.isHovered = true; _focusedDirection = SectorDirection.None; } },
                    () => { s.isHovered = false; }
                );

                s.button.onClick.AddListener(() => ExecuteSectorAction(dir));
            }

            if (downTextTransform != null)
            {
                _downTextStartPos = downTextTransform.position;
                _downTextStartScale = downTextTransform.localScale;
            }

            if (customPlanInput != null)
            {
                if (customPlanInput.textComponent != null) customPlanInput.textComponent.color = Color.white;
                if (customPlanInput.placeholder is TMP_Text ph) ph.color = new Color(1f, 1f, 1f, 0.65f);
                customPlanInput.onSubmit.AddListener(HandleCustomInputSubmit);
                customPlanInput.gameObject.SetActive(false);
            }

            RefreshAuthorText();
        }
        private void Update()
        {
            float dt = Time.unscaledDeltaTime;

            if (_isFlyingText)
            {
                UpdateTextFlyAnimation(dt);
            }
            else if (customPlanInput != null && customPlanInput.gameObject.activeInHierarchy)
            {
                if (Keyboard.current != null && Keyboard.current.escapeKey.wasPressedThisFrame)
                {
                    CloseCustomInput();
                }
            }
            else
            {
                HandleKeyboardAndGamepadInput();
            }

            UpdateVisuals(dt * transitionSpeed);
        }

        private void UpdateTextFlyAnimation(float dt)
        {
            if (downTextTransform == null || customPlanInput == null)
            {
                FinishTextFly();
                return;
            }

            RectTransform targetRect = customPlanInput.GetComponent<RectTransform>();
            downTextTransform.position = Vector3.Lerp(downTextTransform.position, targetRect.position, dt * inputFlySpeed);
            downTextTransform.localScale = Vector3.Lerp(downTextTransform.localScale, targetRect.localScale, dt * inputFlySpeed);

            if (Vector3.Distance(downTextTransform.position, targetRect.position) < 2f)
            {
                FinishTextFly();
            }
        }

        private void FinishTextFly()
        {
            _isFlyingText = false;

            if (downTextTransform != null)
            {
                downTextTransform.gameObject.SetActive(false);
                downTextTransform.position = _downTextStartPos;
                downTextTransform.localScale = _downTextStartScale;
            }

            if (customPlanInput != null)
            {
                customPlanInput.gameObject.SetActive(true);
                customPlanInput.Select();
                customPlanInput.ActivateInputField();
            }
        }

        private void HandleKeyboardAndGamepadInput()
        {
            SectorDirection pressedDir = GetPressedDirectionKey();
            if (pressedDir != SectorDirection.None && IsDirectionAvailable(pressedDir))
            {
                if (_focusedDirection == pressedDir)
                {
                    ExecuteSectorAction(pressedDir);
                    _focusedDirection = SectorDirection.None;
                }
                else
                {
                    _focusedDirection = pressedDir;
                }
                return;
            }

            var kb = Keyboard.current;
            var gp = Gamepad.current;

            if (gp != null)
            {
                Vector2 stick = gp.leftStick.ReadValue();
                if (stick.magnitude > stickDeadzone)
                {
                    if (!_stickWasTilted)
                    {
                        _stickWasTilted = true;
                        SectorDirection stickDir = Mathf.Abs(stick.x) > Mathf.Abs(stick.y)
                            ? (stick.x > 0 ? SectorDirection.Right : SectorDirection.Left)
                            : (stick.y > 0 ? SectorDirection.Up : SectorDirection.Down);

                        if (IsDirectionAvailable(stickDir)) _focusedDirection = stickDir;
                    }
                }
                else
                {
                    _stickWasTilted = false;
                }
            }

            bool confirmPressed = (gp != null && gp.buttonSouth.wasPressedThisFrame) ||
                                  (kb != null && (kb.enterKey.wasPressedThisFrame || kb.spaceKey.wasPressedThisFrame));

            if (_focusedDirection != SectorDirection.None && IsDirectionAvailable(_focusedDirection) && confirmPressed)
            {
                ExecuteSectorAction(_focusedDirection);
                _focusedDirection = SectorDirection.None;
            }
        }

        private SectorDirection GetPressedDirectionKey()
        {
            var kb = Keyboard.current;
            var gp = Gamepad.current;

            if ((kb != null && (kb.upArrowKey.wasPressedThisFrame || kb.wKey.wasPressedThisFrame)) ||
                (gp != null && gp.dpad.up.wasPressedThisFrame)) return SectorDirection.Up;

            if ((kb != null && (kb.leftArrowKey.wasPressedThisFrame || kb.aKey.wasPressedThisFrame)) ||
                (gp != null && gp.dpad.left.wasPressedThisFrame)) return SectorDirection.Left;

            if ((kb != null && (kb.downArrowKey.wasPressedThisFrame || kb.sKey.wasPressedThisFrame)) ||
                (gp != null && gp.dpad.down.wasPressedThisFrame)) return SectorDirection.Down;

            if ((kb != null && (kb.rightArrowKey.wasPressedThisFrame || kb.dKey.wasPressedThisFrame)) ||
                (gp != null && gp.dpad.right.wasPressedThisFrame)) return SectorDirection.Right;

            return SectorDirection.None;
        }
        private bool IsDirectionAvailable(SectorDirection dir)
        {
            return dir != SectorDirection.Up || isAuthorLogActive;
        }

        private void ExecuteSectorAction(SectorDirection dir)
        {
            if (!IsDirectionAvailable(dir)) return;

            switch (dir)
            {
                case SectorDirection.Up:
                    OnAuthorEchoTriggered?.Invoke();
                    break;
                case SectorDirection.Left:
                    OnLeftChoiceSelected?.Invoke(_currentLeftOption);
                    break;
                case SectorDirection.Right:
                    OnRightChoiceSelected?.Invoke(_currentRightOption);
                    break;
                case SectorDirection.Down:
                    if (customPlanInput != null && !customPlanInput.gameObject.activeSelf && !_isFlyingText)
                    {
                        if (downTextTransform != null)
                        {
                            _downTextStartPos = downTextTransform.position;
                            _downTextStartScale = downTextTransform.localScale;
                            downTextTransform.gameObject.SetActive(true);
                            _isFlyingText = true;
                        }
                        else
                        {
                            FinishTextFly();
                        }
                    }
                    break;
            }
        }

        private void CloseCustomInput()
        {
            _isFlyingText = false;

            if (customPlanInput != null)
            {
                customPlanInput.text = string.Empty;
                customPlanInput.gameObject.SetActive(false);
            }

            if (downTextTransform != null)
            {
                downTextTransform.position = _downTextStartPos;
                downTextTransform.localScale = _downTextStartScale;
                downTextTransform.gameObject.SetActive(true);
            }

            EventSystem.current?.SetSelectedGameObject(null);
        }

        private void UpdateVisuals(float smoothFactor)
        {
            Color targetCrossColor = idleCrossColor;

            for (int i = 0; i < _allSectors.Length; i++)
            {
                SectorSlot s = _allSectors[i];
                if (s == null || s.image == null) continue;

                SectorDirection dir = (SectorDirection)i;
                bool isTypingDown = (dir == SectorDirection.Down && ((customPlanInput != null && customPlanInput.gameObject.activeInHierarchy) || _isFlyingText));
                bool isActive = IsDirectionAvailable(dir) && (s.isHovered || _focusedDirection == dir || isTypingDown);

                Vector3 targetScale = isActive ? Vector3.one * hoverScale : Vector3.one;
                s.image.rectTransform.localScale = Vector3.Lerp(s.image.rectTransform.localScale, targetScale, smoothFactor);

                Color targetColor = isActive ? s.toneColor : idleSectorColor;
                s.image.color = Color.Lerp(s.image.color, targetColor, smoothFactor);

                if (isActive) targetCrossColor = s.toneColor;
            }

            if (centerCross != null)
            {
                centerCross.color = Color.Lerp(centerCross.color, targetCrossColor, smoothFactor);
            }
        }

        public void SetAuthorEchoState(bool active, string authorChoiceText = "")
        {
            isAuthorLogActive = active;
            if (upSector != null && upSector.label != null)
            {
                upSector.label.text = active ? authorChoiceText : string.Empty;
            }
            RefreshAuthorText();
        }

        private void RefreshAuthorText()
        {
            if (upSector != null && upSector.label != null)
            {
                upSector.label.gameObject.SetActive(isAuthorLogActive);
            }
        }

        public void ApplyChoicesFromAI(ChoiceOption leftOption, ChoiceOption rightOption)
        {
            _currentLeftOption = leftOption;
            _currentRightOption = rightOption;
            _focusedDirection = SectorDirection.None;

            ApplyOptionToSlot(leftSector, leftOption);
            ApplyOptionToSlot(rightSector, rightOption);
            CloseCustomInput();
        }

        private void ApplyOptionToSlot(SectorSlot slot, ChoiceOption option)
        {
            if (slot == null) return;
            if (slot.label != null) slot.label.text = option != null ? option.text : "...";
            slot.toneColor = GetColorByTone(option?.tone);
        }

        private Color GetColorByTone(string tone)
        {
            if (string.IsNullOrWhiteSpace(tone)) return neutralColor;
            return tone.Trim().ToLowerInvariant() switch
            {
                "aggressive" => aggressiveColor,
                "kind" => kindColor,
                "neutral" => neutralColor,
                _ => neutralColor
            };
        }

        private void HandleCustomInputSubmit(string planText)
        {
            if (string.IsNullOrWhiteSpace(planText)) return;
            string cleanPlan = planText.Trim();
            CloseCustomInput();

            if (requireRealityCheck) OnCustomPlanSubmitted?.Invoke(cleanPlan);
            else OnCustomPlanBypassedToStory?.Invoke(cleanPlan);
        }

        public void ShowChoices(ChoiceOption leftOption, ChoiceOption rightOption)
        {
            gameObject.SetActive(true);
            ApplyChoicesFromAI(leftOption, rightOption);
        }

        public void HideChoices()
        {
            CloseCustomInput();
            gameObject.SetActive(false);
        }
    }

    public class SectorHoverRelay : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
    {
        private Action _onEnter;
        private Action _onExit;

        public void Init(Action onEnter, Action onExit)
        {
            _onEnter = onEnter;
            _onExit = onExit;
        }

        public void OnPointerEnter(PointerEventData eventData) => _onEnter?.Invoke();
        public void OnPointerExit(PointerEventData eventData) => _onExit?.Invoke();
    }
}
