using UnityEngine;
using UnityEngine.InputSystem;

[RequireComponent(typeof(Rigidbody))]
public class PlayerMovement25D : MonoBehaviour
{
    [Header("Настройки движения")]
    [SerializeField] private float moveSpeed = 5f;
    [SerializeField] private float cameraTiltAngle = 20f; // Наклон спрайта к камере

    [Header("Ссылки")]
    [SerializeField] private SpriteRenderer spriteRenderer;

    private Rigidbody rb;
    private Vector2 moveInput;
    public bool canMove = true; // ИИ-режиссёр переключает это при старте диалога

    private void Awake()
    {
        rb = GetComponent<Rigidbody>();
        // Замораживаем вращение, чтобы плоский персонаж не падал при столкновении
        rb.freezeRotation = true;

        // Наклоняем спрайт к ортографической камере, чтобы не выглядел сплющенным
        transform.rotation = Quaternion.Euler(cameraTiltAngle, 0f, 0f);
    }

    private void Update()
    {
        if (!canMove)
        {
            moveInput = Vector2.zero;
            return;
        }

        // Читаем ввод с WASD / стрелок (работает в Unity 6 из коробки)
        Vector2 input = Vector2.zero;
        if (Keyboard.current != null)
        {
            if (Keyboard.current.wKey.isPressed || Keyboard.current.upArrowKey.isPressed) input.y += 1;
            if (Keyboard.current.sKey.isPressed || Keyboard.current.downArrowKey.isPressed) input.y -= 1;
            if (Keyboard.current.aKey.isPressed || Keyboard.current.leftArrowKey.isPressed) input.x -= 1;
            if (Keyboard.current.dKey.isPressed || Keyboard.current.rightArrowKey.isPressed) input.x += 1;
        }

        // Поддержка левого стика геймпада
        if (Gamepad.current != null && input == Vector2.zero)
        {
            input = Gamepad.current.leftStick.ReadValue();
        }

        moveInput = input.normalized;

        // Разворот плоского персонажа влево/вправо
        if (spriteRenderer != null && Mathf.Abs(moveInput.x) > 0.05f)
        {
            spriteRenderer.flipX = moveInput.x < 0;
        }
    }

    private void FixedUpdate()
    {
        // Двигаем по X (влево-вправо) и Z (вглубь сцены), сохраняя гравитацию по Y
        Vector3 velocity = new Vector3(moveInput.x * moveSpeed, rb.linearVelocity.y, moveInput.y * moveSpeed);
        rb.linearVelocity = velocity;
    }
}
